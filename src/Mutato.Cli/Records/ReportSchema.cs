using System.Text.Json;
using System.Text.Json.Nodes;
using Mutato.Cli.Model;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Records;

/// <summary>
/// Emits the standard mutation-testing report schema (the JSON the official
/// <c>mutation-test-report-app</c> viewer and the Stryker dashboard consume).
/// Schema: https://github.com/stryker-mutator/mutation-testing-elements
/// </summary>
internal static class ReportSchema
{
    /// <summary>schemaVersion is "1"/"2" only — NOT the package version.</summary>
    public const string SchemaVersion = "1";

    public static string Status(MutantStatus s) => s switch
    {
        MutantStatus.Killed => "Killed",
        MutantStatus.Timeout => "Timeout",
        MutantStatus.Survived => "Survived",
        MutantStatus.NoCoverage => "NoCoverage",
        MutantStatus.CompileError => "CompileError",
        _ => "Pending",
    };

    /// <summary>The applied mutation text shown by the viewer at the mutant's span.</summary>
    public static string Replacement(Mutant m)
    {
        if (m.Replacement is not null)
        {
            return m.Replacement.Length == 0 ? "/* removed */" : m.Replacement;
        }

        var i = m.Symbol.IndexOf("->", StringComparison.Ordinal);
        return (i < 0 ? m.Symbol : m.Symbol[(i + 2)..]).Trim();
    }

    /// <summary>The grades a viewer colours scores by, as the run summary does: the run's thresholds.high and break are
    /// the schema's high and low. Unset, they are the schema's own defaults (80 / 60), with the default low clamped so
    /// a viewer never reads high below it. High is never below the break (a <c>--threshold-break</c> can override the
    /// config's break past its high), so a score that fails the run never reads green. A break with no high is both,
    /// so the one grade the run was given is the only one shown: a score that clears it never reads as a
    /// warning.</summary>
    public static (int High, int Low) Thresholds(int? high, int? low)
    {
        var reportHigh = Math.Max(high ?? low ?? 80, low ?? 0);
        return (reportHigh, Math.Min(low ?? 60, reportHigh));
    }

    /// <summary>Build the full report JSON for the mutants that mapped to source. Statuses come
    /// from the <paramref name="outcome"/>'s verdicts — the same snapshot every other sink reads. <paramref name="tests"/>
    /// names the tests <c>killedBy</c> and <c>coveredBy</c> refer to, as the schema's <c>testFiles</c>.
    /// <paramref name="targetOf"/> names each mutant's target in a run with several (null with one): the schema keys
    /// files by path alone, so a source file compiled into several targets (a linked file) lists each target's mutants
    /// side by side, and each says which it is. <paramref name="diff"/> is what a <c>--since</c> run was compared with,
    /// carried in the schema's free-form <c>config</c>: the schema has no field for a partial report. When such a run had
    /// nothing to mutate, <paramref name="nothingToMutate"/> says why the report is empty; when it passed its break only by the
    /// mutant a diff is excused, <paramref name="breakExcused"/> says so. <paramref name="noScore"/> says why the run gives
    /// no score: a viewer works one out from the statuses, so every scored mutant is then Ignored.</summary>
    public static string BuildReport(
        RunOutcome outcome,
        int? high = null, int? low = null,
        IReadOnlyDictionary<int, string[]>? coveredBy = null,
        ReportTests? tests = null,
        Func<Mutant, string>? targetOf = null,
        DiffScope? diff = null,
        string? nothingToMutate = null,
        string? breakExcused = null,
        string? noScore = null)
    {
        var (reportHigh, reportLow) = Thresholds(high, low);

        var sourceCache = new Dictionary<string, string>();

        string Source(string f) => sourceCache.TryGetValue(f, out var s) ? s
            : (sourceCache[f] = File.Exists(f) ? File.ReadAllText(f) : "");

        var files = new JsonObject();
        foreach (var byFile in outcome.Catalog.Concat(outcome.Disabled).Where(m => m.Source is not null)
            .GroupBy(m => m.Source!.File))
        {
            var src = Source(byFile.Key);
            if (src.Length == 0)
            {
                continue;
            }

            var arr = new JsonArray();
            var linked = targetOf is not null && byFile.Select(targetOf).Distinct(StringComparer.Ordinal).Skip(1).Any();
            foreach (var m in byFile.OrderBy(m => m.Source!.StartLine).ThenBy(m => m.Id))
            {
                var s = m.Source!;

                // The span is the exact rewritten node and Replacement the exact new
                // text — the ideal form for the viewer (precise sub-line highlight).
                var location = new JsonObject
                {
                    ["start"] = new JsonObject { ["line"] = s.StartLine, ["column"] = s.StartColumn },
                    ["end"] = new JsonObject { ["line"] = s.EndLine, ["column"] = s.EndColumn },
                };
                var replacement = Replacement(m);

                var verdict = outcome.Of(m);
                bool firstTouch = outcome.FirstTouchLeftWarm.Contains(m.Id);
                bool unverified = outcome.IsUnverified(m);
                bool unconfirmed = outcome.IsUnconfirmed(m);
                bool leftOut = m.IsData || unverified || unconfirmed || m.Disabled is not null;
                bool unscored = noScore is not null && !leftOut && verdict.Status is MutantStatus.Killed
                    or MutantStatus.Timeout or MutantStatus.Survived or MutantStatus.NoCoverage;
                var node = new JsonObject
                {
                    ["id"] = m.Id.ToString(),
                    ["mutatorName"] = m.Operator,
                    ["replacement"] = replacement,
                    // A linked file's rows say which target each is in where a viewer shows them; the schema has no
                    // field for it.
                    ["description"] = linked ? $"{m.Symbol} (in {targetOf!(m)})" : m.Symbol,
                    // Static-data-table entries (--data-detail), unverified first-touch survivors and unconfirmed
                    // kills are reported as Ignored so the Stryker viewer/dashboard leaves them out of the score, exactly as we
                    // do, as is every mutant of a run that gives no score; the real Killed/Survived outcome is preserved
                    // in statusReason.
                    ["status"] = leftOut || unscored ? "Ignored" : Status(verdict.Status),
                    ["location"] = location,
                };
                // Beside the schema's own fields, which it allows: the target, for a reader of a run with several.
                if (targetOf is not null)
                {
                    node["target"] = targetOf(m);
                }
                // Provenance: the test that scored a kill, in the id space coveredBy uses so
                // the viewer links the two, and a line on which path decided the verdict and why.
                if (verdict.KilledBy is { } killer)
                {
                    node["killedBy"] = new JsonArray(killer);
                }
                // Most specific first: why an Ignored mutant is ignored (the disable comment's reason, or its data or
                // unverified or unconfirmed marker with the verdict it would have had), then a caveat on the verdict, then the path
                // that decided it.
                string?[] reasons =
                [
                    m.Disabled,
                    m.IsData ? $"data-coverage: {Status(verdict.Status)}" : null,
                    unverified ? "unverified: Survived" : null,
                    unconfirmed ? $"unconfirmed: {Status(verdict.Status)}" : null,
                    unscored ? $"no score: {Status(verdict.Status)}" : null,
                    verdict.Unconfirmed ? RunOutcome.WhyUnconfirmed(verdict) : null,
                    firstTouch ? RunOutcome.FirstTouchLeftWarmReason : null,
                    verdict.Reason ?? verdict.InferredReason,
                ];
                if (reasons.OfType<string>().ToList() is { Count: > 0 } parts)
                {
                    node["statusReason"] = string.Join("; ", parts);
                }
                if (coveredBy is not null && coveredBy.TryGetValue(m.Id, out var cov) && cov.Length > 0)
                {
                    node["coveredBy"] = new JsonArray(cov.Select(c => (JsonNode)c!).ToArray());
                }

                arr.Add(node);
            }
            files[byFile.Key] = new JsonObject
            {
                ["language"] = "cs",
                ["source"] = src,
                ["mutants"] = arr,
            };
        }

        var report = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["thresholds"] = new JsonObject { ["high"] = reportHigh, ["low"] = reportLow },
            ["files"] = files,
        };
        var config = new JsonObject();
        if (noScore is not null)
        {
            config["noScore"] = noScore;
        }
        if (diff is not null)
        {
            var scope = new JsonObject
            {
                ["label"] = diff.Label,
                ["since"] = diff.Since,
                ["base"] = diff.Base,
            };
            if (nothingToMutate is not null)
            {
                scope["nothingToMutate"] = nothingToMutate;
            }
            if (breakExcused is not null)
            {
                scope["breakExcused"] = breakExcused;
            }
            config["diff"] = scope;
        }
        if (config.Count > 0)
        {
            report["config"] = config;
        }
        if (tests is { Files.Count: > 0 })
        {
            var testFiles = new JsonObject();
            foreach (var (file, inFile) in tests.Files)
            {
                testFiles[file] = new JsonObject
                {
                    ["tests"] = new JsonArray(inFile
                        .Select(t => (JsonNode)new JsonObject { ["id"] = t.Id, ["name"] = t.Name })
                        .ToArray()),
                };
            }
            report["testFiles"] = testFiles;
        }
        return report.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    /// <summary>One mutant's live SSE payload (Partial&lt;MutantResult&gt;).</summary>
    public static string MutantTestedData(
        Mutant m,
        MutantStatus status,
        IReadOnlyDictionary<int, string[]>? coveredBy = null)
    {
        var o = new JsonObject { ["id"] = m.Id.ToString(), ["status"] = Status(status) };
        if (coveredBy is not null && coveredBy.TryGetValue(m.Id, out var cov) && cov.Length > 0)
        {
            o["coveredBy"] = new JsonArray(cov.Select(c => (JsonNode)c!).ToArray());
        }

        return o.ToJsonString();
    }
}
