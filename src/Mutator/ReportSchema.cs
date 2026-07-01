using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mutator;

/// <summary>
/// Emits the standard mutation-testing report schema (the JSON the official
/// <c>mutation-test-report-app</c> viewer and the Stryker dashboard consume).
/// Schema: https://github.com/stryker-mutator/mutation-testing-elements
/// </summary>
public static class ReportSchema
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
        if (m.Operator == "BlockRemoval") return "/* removed */";
        var i = m.Symbol.IndexOf("->", StringComparison.Ordinal);
        return (i < 0 ? m.Symbol : m.Symbol[(i + 2)..]).Trim();
    }

    /// <summary>Build the full report JSON for the mutants that mapped to source.</summary>
    public static string BuildReport(
        IEnumerable<Mutant> mutants,
        int high = 80, int low = 60,
        IReadOnlyDictionary<int, string[]>? coveredBy = null)
    {
        var sourceCache = new Dictionary<string, string>();
        string Source(string f) => sourceCache.TryGetValue(f, out var s) ? s
            : (sourceCache[f] = File.Exists(f) ? File.ReadAllText(f) : "");

        var files = new JsonObject();
        foreach (var byFile in mutants.Where(m => m.Source is not null)
                     .GroupBy(m => m.Source!.File))
        {
            var src = Source(byFile.Key);
            if (src.Length == 0) continue;
            var arr = new JsonArray();
            foreach (var m in byFile.OrderBy(m => m.Source!.StartLine).ThenBy(m => m.Id))
            {
                var s = m.Source!;

                // Prefer the EFFECTIVE source diff: replace the whole line with the
                // mutated line (so the viewer shows a real before/after). Fall back
                // to the sequence-point span + token when the exact edit can't be
                // derived from IL (lowered/compound/nameof).
                JsonObject location;
                string replacement;
                var (origLine, mutatedLine) = MutantPresenter.MutatedLine(m);
                if (mutatedLine is not null && s.StartLine == s.EndLine)
                {
                    location = new JsonObject
                    {
                        ["start"] = new JsonObject { ["line"] = s.StartLine, ["column"] = 1 },
                        ["end"] = new JsonObject { ["line"] = s.StartLine, ["column"] = origLine.Length + 1 },
                    };
                    replacement = mutatedLine;
                }
                else
                {
                    location = new JsonObject
                    {
                        ["start"] = new JsonObject { ["line"] = s.StartLine, ["column"] = s.StartColumn },
                        ["end"] = new JsonObject { ["line"] = s.EndLine, ["column"] = s.EndColumn },
                    };
                    replacement = Replacement(m);
                }

                var node = new JsonObject
                {
                    ["id"] = m.Id.ToString(),
                    ["mutatorName"] = m.Operator,
                    ["replacement"] = replacement,
                    ["description"] = m.Symbol,
                    ["status"] = Status(m.Status),
                    ["location"] = location,
                };
                if (coveredBy is not null && coveredBy.TryGetValue(m.Id, out var cov) && cov.Length > 0)
                    node["coveredBy"] = new JsonArray(cov.Select(c => (JsonNode)c!).ToArray());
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
            ["thresholds"] = new JsonObject { ["high"] = high, ["low"] = low },
            ["files"] = files,
        };
        return report.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    /// <summary>One mutant's live SSE payload (Partial&lt;MutantResult&gt;).</summary>
    public static string MutantTestedData(Mutant m, IReadOnlyDictionary<int, string[]>? coveredBy = null)
    {
        var o = new JsonObject { ["id"] = m.Id.ToString(), ["status"] = Status(m.Status) };
        if (coveredBy is not null && coveredBy.TryGetValue(m.Id, out var cov) && cov.Length > 0)
            o["coveredBy"] = new JsonArray(cov.Select(c => (JsonNode)c!).ToArray());
        return o.ToJsonString();
    }
}
