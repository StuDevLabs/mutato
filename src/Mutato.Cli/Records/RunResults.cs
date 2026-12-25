using System.Text.Json;
using System.Text.Json.Serialization;
using Mutato.Cli.Coverage;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Scope;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Records;

/// <summary>One covering test, as the results file lists it once for every mutant that names it.</summary>
internal sealed record ResultTest
{
    public required string Name
    {
        get; init;
    }
    /// <summary>Its unmutated duration, from the coverage pass; null when the host didn't time it.</summary>
    public double? BaselineMs
    {
        get; init;
    }
    /// <summary>The suite <see cref="Name"/> leads with, in a run with several; null with one.</summary>
    public string? Suite
    {
        get; init;
    }
    /// <summary>Its class, read off its name; null when the name doesn't say.</summary>
    public string? Class
    {
        get; init;
    }
}

/// <summary>One mutant of a detached run, as <c>results.json</c> keeps it.</summary>
internal sealed record ResultMutant
{
    /// <summary>The <see cref="MutantHandles">mutant handle</see>: stable across edits to tests and to other code.
    /// </summary>
    public required string Handle
    {
        get; init;
    }
    /// <summary>The source file, relative to the repo directory, with forward slashes.</summary>
    public required string File
    {
        get; init;
    }
    public int Line
    {
        get; init;
    }
    public int Column
    {
        get; init;
    }
    public int EndLine
    {
        get; init;
    }
    public int EndColumn
    {
        get; init;
    }
    public required string Operator
    {
        get; init;
    }
    /// <summary>The operator's own description of the change (<c>&gt;  -&gt;  &gt;=</c>).</summary>
    public required string Description
    {
        get; init;
    }
    /// <summary>The source text the mutant replaces, capped at <see cref="RunResults.MaxText"/> characters.</summary>
    public required string Original
    {
        get; init;
    }
    /// <summary>What replaces it when the mutant is active ("" when the code is removed).</summary>
    public string? Replacement
    {
        get; init;
    }
    /// <summary>A hash of the whole lines its span covers, as its handle's key read them (<see cref="RunResults.LinesHash"/>):
    /// what a recheck checks the lines against before it trusts them. Null when the file couldn't be read.</summary>
    public string? Lines
    {
        get; init;
    }
    /// <summary>The member the mutant belongs to, <c>Type.Member</c>, as <c>--filter</c> takes it back: a lambda's
    /// member, a property by its own name.</summary>
    public required string Member
    {
        get; init;
    }
    /// <summary>The member's documentation id (<c>M:Ns.Type.Parse(System.String)</c>), which <c>--filter</c> also
    /// takes, to name one overload. Null for F#, whose members are named by <see cref="Member"/> alone.</summary>
    public string? Signature
    {
        get; init;
    }
    /// <summary><see cref="RunResults.Status"/>, or <see cref="RunResults.Ignored"/> for a mutant never run.</summary>
    public required string Status
    {
        get; init;
    }
    /// <summary>Which path decided the verdict and on what evidence.</summary>
    public string? Reason
    {
        get; init;
    }
    /// <summary>Why mutato doesn't stand behind this verdict (never scored, a timeout inferred from a budget, a
    /// first-touch verdict left warm); null for one it does.</summary>
    public string? TrustNote
    {
        get; init;
    }
    /// <summary>The test that scored the kill, as an index into <see cref="RunResults.Tests"/>.</summary>
    public int? KilledBy
    {
        get; init;
    }
    /// <summary>The covering tests, as indices into <see cref="RunResults.Tests"/>: at most
    /// <see cref="RunResults.MaxTestsPerMutant"/>, and <see cref="TestCount"/> says how many there were.</summary>
    public IReadOnlyList<int> Tests
    {
        get; init;
    } = [];
    public int TestCount
    {
        get; init;
    }
    /// <summary>The target project the mutant belongs to, in a run with several.</summary>
    public string? Target
    {
        get; init;
    }
}

/// <summary>The run's totals, as the summary counts them.</summary>
internal sealed record ResultTotals
{
    public int Killed
    {
        get; init;
    }
    public int Survived
    {
        get; init;
    }
    public int NoCoverage
    {
        get; init;
    }
    /// <summary>Survivors not verified: first touch, over the reroute budget. Not in <see cref="Survived"/> or the
    /// score, and listed in the untrusted group.</summary>
    public int Unverified
    {
        get; init;
    }
    /// <summary>Kills the alone pass stopped before reading again. Not in <see cref="Killed"/> or the score, and listed
    /// in the untrusted group.</summary>
    public int Unconfirmed
    {
        get; init;
    }
    /// <summary>Mutants a disable comment took out of the run (ADR 0004): never run, in no other count or the score,
    /// and listed with status <see cref="RunResults.Ignored"/>.</summary>
    public int Ignored
    {
        get; init;
    }
    public int Timeouts
    {
        get; init;
    }
    public int Pending
    {
        get; init;
    }
    /// <summary>0 when nothing was scored, and when <see cref="NoScore"/> says why there is none.</summary>
    public double Score
    {
        get; init;
    }
    /// <summary>Why the run gives no score though it counts kills (<see cref="RunSummary.SystemicNoteFor"/>); null, and
    /// left out of the JSON, when it gives one.</summary>
    public string? NoScore
    {
        get; init;
    }

    /// <summary>The score in words: "score 75%", or why there is none.</summary>
    [JsonIgnore]
    public string ScoreText =>
        NoScore
        ?? (ExitCodes.LeftOutOnly(Killed, Survived, NoCoverage, Unverified + Unconfirmed)
            ? RunOutcome.NoVerifiedScore(Unverified, Unconfirmed)
            : $"score {Score:0.#}%");

    /// <summary>Recomputes <see cref="Score"/> from the stored counts using the unified formula (NoCoverage as
    /// survived), so an older results file cannot surface a covered-basis score.</summary>
    internal ResultTotals WithUnifiedScore()
    {
        int denom = NoScore is null ? Killed + Survived + NoCoverage : 0;
        return this with { Score = denom == 0 ? 0 : Math.Round(100.0 * Killed / denom, 1) };
    }
}

/// <summary>
/// A detached run's <c>results.json</c>: every mutant with its handle, place, change, verdict and covering
/// tests, written beside the report when the run ends (or is cancelled). The query surfaces (<c>mutato survivors</c>,
/// <c>mutato mutant</c>, the MCP tools) read only this and the source, and only ever return a bounded slice of it.
/// </summary>
internal sealed record RunResults
{
    public const string FileName = "results.json";
    public const int MaxText = 2000;
    public const int MaxTestsPerMutant = 100;

    /// <summary>The status of a mutant taken out of the run before it started (<see cref="RunOutcome.Disabled"/>):
    /// its <see cref="ResultMutant.Reason"/> says what took it out.</summary>
    public const string Ignored = "ignored";

    public required ResultTotals Totals
    {
        get; init;
    }
    /// <summary>The run's trust notes, as the report's banner shows them.</summary>
    public IReadOnlyList<string> Trust
    {
        get; init;
    } = [];
    public bool Aborted
    {
        get; init;
    }
    /// <summary>What a <c>--since</c> run was compared with, which its totals and mutants are limited to; null for any
    /// other run.</summary>
    public DiffScope? Diff
    {
        get; init;
    }
    public IReadOnlyList<ResultTest> Tests
    {
        get; init;
    } = [];
    public IReadOnlyList<ResultMutant> Mutants
    {
        get; init;
    } = [];

    public static string PathIn(string runDir) => Path.Combine(runDir, FileName);

    /// <summary>A verdict as the results name it.</summary>
    public static string Status(MutantStatus s) => s switch
    {
        MutantStatus.Killed => "killed",
        MutantStatus.Survived => "survived",
        MutantStatus.NoCoverage => "noCoverage",
        MutantStatus.Timeout => "timeout",
        MutantStatus.CompileError => "compileError",
        _ => "pending",
    };

    /// <summary>The results of a finished run, from what its report is made of.</summary>
    /// <param name="keyCatalog">Every mutant the build made, the run's scope or not: a handle's ordinal counts identical
    /// mutants in one member, so it is taken over the whole build, as the run history's keys are.</param>
    /// <param name="reportTests">The tests by name, as the reports name them.</param>
    /// <param name="targetOf">Each mutant's target in a run with several; null with one, named by
    /// <paramref name="targetName"/>.</param>
    /// <param name="noScore">Why the run gives no score; null when it gives one.</param>
    /// <param name="divergent">The mutants the isolation audit got another verdict for in another order.</param>
    /// <param name="sourcesFrom">When the build read the sources: a file written since is not the one it built. The
    /// default is when this process started.</param>
    public static RunResults From(RunOutcome outcome, IReadOnlyList<Mutant> keyCatalog, string repoDir,
        IReadOnlyDictionary<int, string[]> coveredBy,
        IReadOnlyDictionary<string, double> baselines, ReportTests reportTests, IReadOnlyList<string> trust,
        Func<Mutant, string>? targetOf,
        string targetName, int timeouts, bool aborted, DateTime? sourcesFrom = null,
        IReadOnlyCollection<int>? divergent = null, string? noScore = null)
    {
        var auditDivergent = divergent?.ToHashSet() ?? [];
        var handles = MutantHandles.For(keyCatalog, repoDir, targetOf ?? (_ => targetName));
        var runStarted = sourcesFrom ?? RunStartedUtc();
        var tests = new List<ResultTest>();
        var testIndex = new Dictionary<string, int>(StringComparer.Ordinal);

        int IndexOf(string uid)
        {
            if (!testIndex.TryGetValue(uid, out var i))
            {
                i = tests.Count;
                testIndex[uid] = i;
                var name = reportTests.NameOf(uid);
                var suite = reportTests.SuiteOf(uid);
                tests.Add(new ResultTest
                {
                    Name = name,
                    BaselineMs = baselines.TryGetValue(uid, out var ms) ? Math.Round(ms, 1) : null,
                    Suite = suite,
                    Class = TestSelection.ClassOfQualifiedName(suite is null ? name : name[(suite.Length + 2)..]),
                });
            }
            return i;
        }

        var sources = new SourceLines();
        var mutants = new List<ResultMutant>();

        ResultMutant? Listed(Mutant m, string[] covering)
        {
            if (m.IsData || m.Source is not { } s || !handles.TryGetValue(m.Id, out var handle))
            {
                return null;
            }

            return new ResultMutant
            {
                Handle = handle,
                File = Relative(repoDir, s.File),
                Line = s.StartLine,
                Column = s.StartColumn,
                EndLine = s.EndLine,
                EndColumn = s.EndColumn,
                Operator = m.Operator,
                Description = m.Symbol,
                Original = Cap(BuildTimeSpan(sources, s, runStarted)),
                Lines = sources.Of(s.File) is { } text && s.StartLine >= 1 && s.EndLine <= text.Length
                    && s.EndLine >= s.StartLine
                    ? LinesHash(string.Join('\n', text[(s.StartLine - 1)..s.EndLine]))
                    : null,
                Replacement = m.Replacement is { } r ? Cap(r) : null,
                Member = MemberSelector.Display(m.Owner) ?? m.DeclaringType,
                Signature = MemberSelector.Signature(m.Owner),
                Status = Ignored,
                Tests = covering.Take(MaxTestsPerMutant).Select(IndexOf).ToList(),
                TestCount = covering.Length,
                Target = targetOf?.Invoke(m),
            };
        }

        foreach (var m in outcome.Catalog)
        {
            var covering = coveredBy.GetValueOrDefault(m.Id)?.Where(u => u != CoverageMap.Sentinel).ToArray() ?? [];
            if (Listed(m, covering) is not { } listed)
            {
                continue;
            }

            var verdict = outcome.Of(m);
            mutants.Add(listed with
            {
                Status = Status(verdict.Status),
                Reason = verdict.Reason ?? verdict.InferredReason,
                TrustNote = TrustNoteOf(verdict, outcome.FirstTouchLeftWarm.Contains(m.Id), aborted,
                    auditDivergent.Contains(m.Id)),
                KilledBy = verdict.KilledBy is { } k ? IndexOf(k) : null,
            });
        }

        // Never run, so no verdict and no tests: listed for what took them out, as the HTML report lists them.
        var ignored = 0;
        foreach (var m in outcome.Disabled)
        {
            if (Listed(m, []) is { } listed)
            {
                mutants.Add(listed with { Reason = m.Disabled });
                ignored++;
            }
        }

        return new RunResults
        {
            Totals = new ResultTotals
            {
                Killed = outcome.Killed,
                Survived = outcome.Survived,
                NoCoverage = outcome.NoCoverage,
                Unverified = outcome.Unverified,
                Unconfirmed = outcome.Unconfirmed,
                Ignored = ignored,
                Timeouts = timeouts,
                Pending = outcome.Pending,
                Score = noScore is null ? Math.Round(outcome.Score, 1) : 0,
                NoScore = noScore,
            },
            Trust = trust,
            Aborted = aborted,
            Tests = tests,
            Mutants = mutants.OrderBy(x => x.File, StringComparer.Ordinal).ThenBy(x => x.Line).ThenBy(x => x.Column)
                .ToList(),
        };
    }

    /// <summary>Why mutato wouldn't stand behind <paramref name="v"/>: a mutant never scored, a kill left
    /// unconfirmed, a verdict inferred from a budget rather than watched (a cooperative or hard timeout), one the isolation audit got another verdict for, or
    /// one decided where an earlier mutant could have filled the cache it reads. Null for a verdict it does stand behind.</summary>
    internal static string? TrustNoteOf(
        Verdict v,
        bool firstTouchLeftWarm,
        bool aborted,
        bool auditDivergent = false) =>
        v.Status == MutantStatus.Pending
            ? aborted
                ? "never scored: the run was cancelled before it got here"
                : "never scored: mutato reached no verdict"
            : v.Unconfirmed
                ? RunOutcome.WhyUnconfirmed(v)
                : v.Status == MutantStatus.Timeout || v.Inferred
                    ? $"timed out rather than failed a test ({v.InferredReason ?? "past its budget"}); a busy machine can cause that"
                    : v.DeadlineEnded
                        ? "killed when a deadline guard stopped a wait, not by a failing assertion; a busy machine can cause that"
                        : auditDivergent
                            ? "the isolation audit re-decided it in another order and got another verdict: treat it as unknown"
                            : firstTouchLeftWarm
                                ? RunOutcome.FirstTouchLeftWarmReason
                                : null;

    /// <summary>A short hash of source lines, for telling later whether they are the same.</summary>
    internal static string LinesHash(string lines) => ShortHash.Of(lines, 16);

    private static string Cap(string s) => s.Length <= MaxText ? s : s[..MaxText] + "…";

    /// <summary>The mutant's source text as the build saw it. The build records a one-line span's text whole. Of a span
    /// over several lines it records only the first line, so the rest is read from the file, and only from a file not
    /// written since the run started: a run can take long enough for the file to be edited meanwhile, on any of the
    /// span's lines. Otherwise it is the first line, marked as cut.</summary>
    private static string BuildTimeSpan(SourceLines sources, SourceInfo s, DateTime runStartedUtc) =>
        s.StartLine == s.EndLine
            ? s.SpanText
            : UnwrittenSince(s.File, runStartedUtc) && sources.Span(s) is { } live
                ? live
                : s.LineText.Trim() + " …";

    private static bool UnwrittenSince(string file, DateTime utc)
    {
        try
        {
            return File.Exists(file) && File.GetLastWriteTimeUtc(file) < utc;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static DateTime RunStartedUtc()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return self.StartTime.ToUniversalTime();
    }

    internal static string Relative(string repoDir, string path)
    {
        var rel = Path.GetRelativePath(repoDir, path);
        return (rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel) ? path : rel).Replace(
            '\\',
            '/');
    }

    public void Write(string runDir)
    {
        var path = PathIn(runDir);
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(this, RunResultsJsonContext.Default.RunResults));
    }

    public static RunResults? Read(string runDir)
    {
        try
        {
            var path = PathIn(runDir);
            return File.Exists(path)
                && JsonSerializer.Deserialize(File.ReadAllText(path), RunResultsJsonContext.Default.RunResults)
                    is { } results
                ? results with { Totals = results.Totals.WithUnifiedScore() }
                : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The source files' lines, read once each.</summary>
    internal sealed class SourceLines
    {
        private readonly Dictionary<string, string[]?> files = new(StringComparer.Ordinal);

        public string[]? Of(string file)
        {
            if (!files.TryGetValue(file, out var lines))
            {
                try
                {
                    lines = File.Exists(file)
                        ? File.ReadAllText(file).Split('\n').Select(l => l.TrimEnd('\r')).ToArray()
                        : null;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    lines = null;
                }
                files[file] = lines;
            }
            return lines;
        }

        /// <summary>The exact text of a span, across lines; null when the file no longer holds it.</summary>
        public string? Span(SourceInfo s)
        {
            if (Of(s.File) is not { } lines || s.StartLine < 1 || s.EndLine > lines.Length || s.EndLine < s.StartLine)
            {
                return null;
            }

            var first = lines[s.StartLine - 1];
            var last = lines[s.EndLine - 1];
            var startCol = Math.Clamp(s.StartColumn - 1, 0, first.Length);
            var endCol = Math.Clamp(s.EndColumn - 1, 0, last.Length);
            if (s.StartLine == s.EndLine)
            {
                return endCol >= startCol ? first[startCol..endCol] : first.Trim();
            }

            return string.Join('\n',
                [first[startCol..], .. lines[s.StartLine..(s.EndLine - 1)], last[..endCol]]);
        }
    }
}

/// <summary>
/// The mutant handle: a name for one mutant that a later run gives the same mutant, so an agent can write
/// tests and then recheck exactly the mutants it aimed at. It is a short hash of the run history's own key for the
/// mutant (<see cref="MutantKeys"/>): the file, the containing member, the operator, the mutant's change, and the
/// source lines its span covers, with columns, plus an ordinal for identical mutants in one member. So test code
/// never moves a handle, and neither does an edit elsewhere in the file (no line numbers are in it); an edit to the
/// mutant's own lines makes it a different mutant, with a different handle. The file is taken relative to the repo
/// directory, and the target's name (its assembly file) is part of the hash, so a file compiled into two targets (a
/// linked file) gives each of its mutants one handle per target, whichever targets a run has.
/// </summary>
internal static class MutantHandles
{
    public const int Length = 12;

    /// <summary>Every mutant's handle, keyed by its id; <paramref name="targetOf"/> names the target (the assembly
    /// file) each one is compiled into.</summary>
    public static Dictionary<int, string> For(IReadOnlyList<Mutant> catalog, string repoDir,
        Func<Mutant, string> targetOf) =>
        // Keyed target by target, with the target's name in the hash, as the run history keeps one history per target:
        // a file linked into two targets has a mutant in each with the same key, and neither takes an ordinal from the
        // other, so a handle depends neither on the catalog's order nor on which other targets the run had.
        catalog.GroupBy(targetOf, StringComparer.Ordinal)
            .SelectMany(
                g => MutantKeys.Readable(g, repoDir).Select(kv => (Id: kv.Key, Handle: Hash($"{g.Key}|{kv.Value}"))))
            .ToDictionary(x => x.Id, x => x.Handle);

    /// <summary>True for a string shaped like a handle.</summary>
    public static bool IsHandle(string s) => s.Length == Length && s.All(char.IsAsciiHexDigitLower);

    private static string Hash(string key) => ShortHash.Of(key, Length);
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RunResults))]
internal sealed partial class RunResultsJsonContext : JsonSerializerContext;
