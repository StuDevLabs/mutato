using System.Globalization;

namespace Mutato.Cli;

// The worker stdio protocol, both directions, in one place. The write side lives here as
// Format* methods (the orchestrator formats commands, WarmHostLoop formats replies) and the
// read side as typed Parse methods, so producer and consumers cannot drift. The shapes:
//
//   commands (orchestrator -> worker):
//     COVER <covfile> · RECHECK <covfile> · RECHECKPART <covfile> · STATS · BYE
//                                                  (RECHECKPART: only the tests <covfile>.part lists)
//     RUN <id> <timeoutMs> <inactivityMs> <envelopeCeiling> [r]\t<uid[\x1f perTestBudgetMs[\x1f s]]>...
//                                                  (r: clean-replay the killer inline;
//                                                   s: the test skipped itself in the coverage pass)
//   replies (worker -> orchestrator):
//     READY <cases> PRG [<host>[\t<fallback reason>]]  (the host the worker really built; see ReadyLine)
//     COVERED <mutantsCovered> <passed> <failed>   (ends a COVER pass)
//     RECHECKED <mutantsCovered> <passed> <failed> [<expected>]
//                                                  (ends a RECHECK or RECHECKPART pass; -1 = host can't do it;
//                                                   expected: see RecheckResult, after RECHECKPART only)
//     RES <mutantId> <passed> <failed> <cancelled(0|1|2)> <carriedFrom> [<runMs> <testMs> [<messageHash>
//         [<skipped> [<passedTests> [<reach> [<cleanReplay> [<exiting>]]]]]]]
//         [\t<killedByUid>\t<detail>[\t<snapshotFile>]]
//                                                  (the tail names the first failing test;
//                                                   carriedFrom: see CarriedExceptions,
//                                                   runMs/testMs/messageHash/skipped/passedTests/reach/cleanReplay/
//                                                   exiting: see RunResult, optional on read, "-" for one absent before
//                                                   a present one; carriedFrom also optional on read)
//     PRG <n>                                      (heartbeat; consumed inline by the readers)
//     PRG <id> idle                                (a RUN with no test running: set-up, teardown)
//     STATS <k>=<v> ...                            (diagnostic only — see WarmHostLoop.Stats)
//     BIND <count> <assembly>                      (unsolicited; a name that keeps failing to bind)
//     QUIRK <name> <applied|unsupported|failed> <detail>  (just before COVERED; see SuiteQuirks)
//     RUNNING <total>[\t<name>...]                 (unsolicited, in a COVER/RECHECK pass that has
//                                                   stopped moving; see RunningReporter)
//
// Parse returns null for a non-matching or malformed line — callers treat that exactly
// like a missing reply (the conservative "cannot trust this run" path), never as data.

/// <summary>One parsed `RUN` command: the mutant to activate, its budgets, and the covering
/// test uids (each optionally carrying its own per-test budget). Uids may contain spaces
/// (TUnit tree-node ids), never tab or U+001F — hence the two-level separator scheme.
/// <see cref="SkippedInBaseline"/> are the covering tests that skipped themselves in the coverage pass: a
/// skip by one of these, and only these, counts as the test having run.</summary>
internal sealed record RunCommand(int MutantId, int TimeoutMs, int InactivityMs, double EnvelopeCeiling,
    IReadOnlyList<(string Uid, int BudgetMs)> Tests)
{
    public IReadOnlySet<string> SkippedInBaseline
    {
        get; init;
    } = new HashSet<string>();

    /// <summary>When true, a clean kill immediately replays its first failing test with no mutant active inside
    /// the worker and reports the outcome on the same <c>RES</c> line.</summary>
    public bool CleanReplay
    {
        get; init;
    }

    /// <summary>Per-test budget sentinel: the producer always sends one, but a missing or
    /// malformed budget parses to 0 = "no per-test watchdog for this uid".</summary>
    public const int NoBudget = 0;

    public static string Format(int mutantId, int timeoutMs, int inactivityMs, double envelopeCeiling,
        IEnumerable<(string Uid, int BudgetMs)> tests, IReadOnlySet<string>? skippedInBaseline = null,
        bool cleanReplay = false) =>
        $"RUN {mutantId} {timeoutMs} {inactivityMs} {envelopeCeiling.ToString(CultureInfo.InvariantCulture)}"
        + (cleanReplay ? " r" : "")
        + string.Concat(tests.Select(t => $"\t{t.Uid}\u001f{t.BudgetMs}"
            + (skippedInBaseline?.Contains(t.Uid) == true ? "\u001fs" : "")));

    public static RunCommand? Parse(string? line)
    {
        if (line is null || !line.StartsWith("RUN ", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = line.Split('\t');
        var head = parts[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (head.Length < 2 || !int.TryParse(head[1], out var id))
        {
            return null;
        }

        int timeoutMs = head.Length > 2 && int.TryParse(head[2], out var t) ? t : 30000;
        int inactivityMs = head.Length > 3 && int.TryParse(head[3], out var i) ? i : 0;
        double envelope = head.Length > 4
            && double.TryParse(head[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var e) ? e : 0;
        bool cleanReplay = head.Length > 5 && head[5] == "r";
        var tests = new List<(string, int)>(parts.Length - 1);
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        for (int p = 1; p < parts.Length; p++)
        {
            var f = parts[p].Split('\u001f');
            if (f[0].Length == 0)
            {
                // A stray/trailing tab. An empty uid would flow into the host's test filter
                // (notably MTP's --filter-uid) as a phantom test — malformed, not data.
                return null;
            }

            tests.Add((f[0], f.Length > 1 && int.TryParse(f[1], out var b) ? b : NoBudget));
            if (f.Length > 2 && f[2] == "s")
            {
                skipped.Add(f[0]);
            }
        }

        return new RunCommand(id, timeoutMs, inactivityMs, envelope, tests)
        {
            SkippedInBaseline = skipped,
            CleanReplay = cleanReplay,
        };
    }
}

/// <summary>One `RES` reply: the verdict counts for a single mutant run.
/// <see cref="Cancelled"/> is the cooperative-timeout flag — the worker cancelled the run
/// at its budget but is still alive (no respawn needed). <see cref="KilledBy"/> and
/// <see cref="Detail"/> name the first failing test and its message when a test failed:
/// the report's <c>killedBy</c>/<c>statusReason</c>, so a disputed kill can be traced to the test
/// that scored it. They ride after a tab because a uid may contain spaces.
/// <see cref="Collision"/> is what the full message says the test may have collided on with another process, which the
/// capped detail may no longer show (see <see cref="Collisions"/>). <see cref="RunMs"/> is the worker's own time on
/// this command and <see cref="TestMs"/> the time its tests reported, which is what splits a mutant's cost
/// into dispatch, host and test time. <see cref="MessageHash"/> tells apart two kills whose full messages
/// differ past the capped detail. All three are for the run trace and never decide a verdict.
/// <see cref="GuardKill"/> marks a kill whose first failure came after a woven guard threw: the deadline
/// ended the run, whatever the host wrote in its failure text. It rides the cancelled field as 2.
/// <see cref="Passed"/> counts passing results, a row each. <see cref="PassedTests"/> counts the covering tests with
/// a passing result, each once, and <see cref="Skipped"/> the covering tests that skipped themselves (or ended
/// inconclusive) in this run and in the coverage pass too and never passed, each once: the RUN command marks
/// which ones the baseline skipped. <see cref="Reach"/> says whether the mutant's own point ran.
/// <see cref="WorkerExiting"/> is true when the worker emitted this clean-kill result just before terminating
/// because a sibling test failed to unwind after bail: the orchestrator must replace the worker rather than
/// reusing it for clean replay or the next mutant.</summary>
internal readonly record struct RunResult(int MutantId, int Passed, int Failed, bool Cancelled,
    string? KilledBy = null, string? Detail = null, int CarriedFrom = 0, string? Collision = null,
    double? RunMs = null, double? TestMs = null, string? MessageHash = null, bool GuardKill = false,
    int Skipped = 0, int? PassedTests = null, Reach Reach = default, CleanReplayOutcome? CleanReplay = null,
    bool WorkerExiting = false)
{
    public static RunResult? Parse(string? line)
    {
        if (line is null)
        {
            return null;
        }

        var parts = line.Split('\t');
        var f = parts[0].Split(' ');
        return f.Length >= 4 && f[0] == "RES"
            && int.TryParse(f[1], out var id)
            && int.TryParse(f[2], out var passed)
            && int.TryParse(f[3], out var failed)
            ? new RunResult(id, passed, failed, Cancelled: f.Length > 4 && f[4] == "1",
                KilledBy: parts.Length > 1 && parts[1].Length > 0 ? parts[1] : null,
                Detail: parts.Length > 2 && parts[2].Length > 0 ? parts[2] : null,
                CarriedFrom: f.Length > 5 && int.TryParse(f[5], out var from) ? from : 0,
                Collision: parts.Length > 3 && parts[3].Length > 0 ? parts[3] : null,
                RunMs: f.Length > 6 ? Millis(f[6]) : null,
                TestMs: f.Length > 7 ? Millis(f[7]) : null,
                MessageHash: f.Length > 8 && f[8].Length > 0 && f[8] != "-" ? f[8] : null,
                GuardKill: f.Length > 4 && f[4] == "2",
                Skipped: f.Length > 9 && int.TryParse(f[9], out var skipped) ? skipped : 0,
                PassedTests: f.Length > 10 && int.TryParse(f[10], out var tests) ? tests : null,
                Reach: f.Length > 11 ? Reach.Parse(f[11]) : default,
                CleanReplay: f.Length > 12 ? CleanReplayOutcome.Parse(f[12]) : null,
                WorkerExiting: f.Length > 13 && f[13] == "X")
            : null;
    }

    private static double? Millis(string field) =>
        double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) ? ms : null;

    /// <summary>A completed, zero-failure run is only trustworthy as a Survivor if it PROVES
    /// every covering test ran: a host silently skips any covering uid it cannot match, so a
    /// zero-/subset-match run (test-id drift between the coverage pass and this run) reports
    /// no failures yet exercised the mutant with fewer tests than covered it — the exact
    /// shape of a false Survived.
    /// <para>A covering test that skips itself at run time (<c>Assert.Ignore</c>, <c>Assert.Inconclusive</c>,
    /// <c>Assert.Skip</c>) can never count as passed, so it counts in <see cref="Skipped"/> instead, but only when
    /// it skipped in the coverage pass too, and once per test. A skip from a test that passed in the
    /// baseline still counts as not run, and so does a test that reported nothing at all, as a worker that ran
    /// none does.</para></summary>
    public bool UnderRan(int coveringTests) => !Cancelled && Failed == 0 && Ran < coveringTests;

    /// <summary>The covering tests this run accounts for, each at most once: those that passed, plus those the
    /// baseline skipped too that skipped again (see <see cref="UnderRan"/>). Passing results stand in for the passed
    /// tests only on a line that doesn't count them, which no worker run writes.</summary>
    public int Ran => (PassedTests ?? Passed) + Skipped;
}

/// <summary>Whether a mutant run's own mutation point ran while it was active. Its covering tests reached it in the
/// coverage pass, but a warm worker can hold what that code builds, cached under an earlier run, so the tests pass this
/// time without running it: a pass that tested nothing. <see cref="UnreachedTests"/> is -1 when the point never ran, and
/// otherwise how many passing covering tests ran without it while others ran it. The default, 0, says it ran, and is also
/// what a worker that doesn't track it reports, so an unknown reach is never taken for an untested pass.</summary>
internal readonly record struct Reach(int UnreachedTests)
{
    public static readonly Reach Ran = new(0);
    public static readonly Reach Never = new(-1);

    public bool NeverRan => UnreachedTests < 0;

    /// <summary>The RES field: <c>U</c> never ran, <c>P&lt;n&gt;</c> n tests ran without it, null ran.</summary>
    public string? Field => NeverRan ? "U" : UnreachedTests > 0
        ? "P" + UnreachedTests.ToString(CultureInfo.InvariantCulture)
        : null;

    /// <summary>What a mutant's run reports. <paramref name="reached"/>: its point ran at all.
    /// <paramref name="passed"/>: of its passed tests, how many the point ran in and how many it didn't, or null when
    /// tests weren't recorded. A split with no test in the set says the host names tests differently in the two places,
    /// not that every test missed the point, so it reads as ran, unless <paramref name="capped"/>: past the hit cap the
    /// set is only the tests the first hits ran in (hits outside any test can fill it), so a passed test outside it may
    /// not have run the point, and is read as not.</summary>
    public static Reach Of(bool reached, (int Reached, int Unreached)? passed, bool capped) =>
        !reached ? Never
            : passed is { Unreached: > 0 } p && (p.Reached > 0 || capped) ? new Reach(p.Unreached)
                : Ran;

    public static Reach Parse(string field) =>
        field == "U" ? Never
            : field.Length > 1 && field[0] == 'P' && int.TryParse(field.AsSpan(1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var n) && n > 0 ? new Reach(n)
                : Ran;
}

/// <summary>Outcome of an inline clean-replay run inside the worker right after a clean kill: whether the failing
/// test passed with no mutant active, and how many milliseconds the replay itself took (separate from the deciding
/// run's <see cref="RunResult.RunMs"/> and <see cref="RunResult.TestMs"/>).</summary>
internal readonly record struct CleanReplayOutcome(bool Passed, double Ms)
{
    /// <summary>The RES field: <c>P&lt;ms&gt;</c> when the replay passed, <c>F&lt;ms&gt;</c> when it failed.</summary>
    public string Field => FormattableString.Invariant($"{(Passed ? 'P' : 'F')}{Ms:F1}");

    public static CleanReplayOutcome? Parse(string field) =>
        field.Length > 1 && field[0] is 'P' or 'F'
        && double.TryParse(field.AsSpan(1), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms)
        && double.IsFinite(ms) && ms >= 0
            ? new CleanReplayOutcome(field[0] == 'P', ms)
            : null;
}

/// <summary>The `READY` line: the case count (0 when the host can't count up front, e.g. MTP), and which
/// host the worker really built. The parent chooses a host but a worker can overrule it: the direct
/// TUnit host falls back to MTP on anything it can't run faithfully, and only the worker knows. Host and
/// reason are optional on read, and the reason comes last, after a tab, because it contains spaces.</summary>
internal readonly record struct ReadyLine(int Cases, bool Prg, string? Host, string? FallbackReason)
{
    public static ReadyLine Parse(string line)
    {
        var parts = line.Split('\t', 2);
        var f = parts[0].Split(' ');
        return new ReadyLine(
            f.Length > 1 && int.TryParse(f[1], out var n) ? n : 0,
            f.Length > 2 && f[2] == "PRG",
            f.Length > 3 && f[3].Length > 0 ? f[3] : null,
            parts.Length > 1 && parts[1].Length > 0 ? parts[1] : null);
    }
}

/// <summary>One `BIND` notice: the worker has asked for <see cref="Assembly"/> and been told
/// "not found" <see cref="Count"/> times. UNSOLICITED — the worker pushes it the moment a name
/// crosses <see cref="BindMissOdometer.RecurringMissThreshold"/> rather than waiting to be asked,
/// because a worker leaves three ways and only the polite <c>BYE</c> could answer a request:
/// recycle and crash both <c>Kill()</c>, which is exactly the set of workers that had the
/// problem. Safe to interleave with anything, because both orchestrator readers discard
/// lines they were not waiting for — the same property `PRG` already relies on.
/// <para>Re-pushed at each further power of ten, so the run's worst count is a real measurement
/// rather than the threshold restated: "just over the line" and "10,000, the whole fixture's
/// leak" are different stories, and the CI guard's number (<c>WorstRepeatedMiss</c>) is the one
/// the field signal is supposed to mirror. At most a handful of lines per worker.</para>
/// <para>The assembly is the FULL display name, and it comes last because it contains spaces —
/// a version skew is the actionable part of it, so truncating to the simple
/// name would drop the thing a user can fix.</para></summary>
internal readonly record struct BindNotice(int Count, string Assembly)
{
    public static BindNotice? Parse(string? line)
    {
        if (line is null || !line.StartsWith("BIND ", StringComparison.Ordinal))
        {
            return null;
        }

        var f = line.Split(' ', 3);
        return f.Length == 3 && int.TryParse(f[1], out var count) && f[2].Length > 0
            ? new BindNotice(count, f[2])
            : null;
    }
}

/// <summary>One `QUIRK` line: what a <see cref="SuiteQuirks"/> fix did in the coverage worker. Sent
/// just before `COVERED`, when the whole suite has run and every library it uses has loaded; the
/// coverage reader reads any line, so it collects these on the way to the reply it is waiting for.
/// The detail comes last because it contains spaces.</summary>
internal sealed record QuirkNotice(string Quirk, QuirkOutcome Outcome, string Detail)
{
    public string Format() => $"QUIRK {Quirk} {Outcome.ToString().ToLowerInvariant()} {Detail}";

    public static QuirkNotice? Parse(string? line)
    {
        if (line is null || !line.StartsWith("QUIRK ", StringComparison.Ordinal))
        {
            return null;
        }

        var f = line.Split(' ', 4);
        return f.Length == 4 && f[1].Length > 0
            && Enum.TryParse<QuirkOutcome>(f[2], ignoreCase: true, out var outcome)
            && Enum.IsDefined(outcome)
            ? new QuirkNotice(f[1], outcome, f[3])
            : null;
    }
}

/// <summary>One `RUNNING` notice: the tests in flight in a pass that has stopped moving, oldest first,
/// which name the culprit if the pass never moves again. Capped at <see cref="MaxNames"/> display names,
/// with <see cref="Total"/> saying how many there were. Names can contain spaces, hence the tabs.</summary>
internal sealed record RunningNotice(int Total, IReadOnlyList<string> Names)
{
    public const int MaxNames = 5;

    public static string Format(IReadOnlyCollection<string> names) =>
        $"RUNNING {names.Count}" + string.Concat(names.Take(MaxNames).Select(
            n => "\t" + WorkerProtocol.OneField(n, WorkerProtocol.MaxDetailChars)));

    public static RunningNotice? Parse(string? line)
    {
        if (line is null || !line.StartsWith("RUNNING ", StringComparison.Ordinal))
        {
            return null;
        }

        var f = line.Split('\t');
        return int.TryParse(f[0].AsSpan(8), out var total) && total >= 0
            ? new RunningNotice(total, f[1..])
            : null;
    }
}

/// <summary>The `COVERED` reply that ends a coverage pass: how many mutants got any
/// coverage, plus the baseline suite verdict.</summary>
internal readonly record struct CoverageResult(int MutantsCovered, int Passed, int Failed)
{
    public static CoverageResult? Parse(string? line)
    {
        if (line is null)
        {
            return null;
        }

        var f = line.Split(' ');
        return f.Length >= 4 && f[0] == "COVERED"
            && int.TryParse(f[1], out var covered)
            && int.TryParse(f[2], out var passed)
            && int.TryParse(f[3], out var failed)
            ? new CoverageResult(covered, passed, failed)
            : null;
    }
}

/// <summary>The `RECHECKED` reply that ends the second unmutated pass. Same shape as
/// <see cref="CoverageResult"/>, kept distinct so a reader cannot confuse the authoritative
/// coverage pass with the throwaway comparison pass. <see cref="MutantsCovered"/> is -1 when
/// the host does not implement a second pass, which the orchestrator reports rather than
/// treating as "nothing was covered" (that would flag every mutant as first-touch-only).
/// <see cref="Expected"/> is how many results the coverage pass passed in the tests a RECHECKPART pass was given; null
/// for a pass over the whole suite, which is held to all of them.</summary>
internal readonly record struct RecheckResult(int MutantsCovered, int Passed, int Failed, int? Expected = null)
{
    public bool Unsupported => MutantsCovered < 0;

    /// <summary>How many results the pass should have passed, given the coverage pass's count.</summary>
    public int ExpectedOf(int firstPassed) => Expected ?? firstPassed;

    /// <summary>Whether the tests ran as they did in the coverage pass, which passed <paramref name="firstPassed"/>
    /// results over the whole suite.</summary>
    public bool Reproduced(int firstPassed) => !Unsupported && Failed == 0 && Passed >= ExpectedOf(firstPassed);

    public static RecheckResult? Parse(string? line)
    {
        if (line is null)
        {
            return null;
        }

        var f = line.Split(' ');
        return f.Length >= 4 && f[0] == "RECHECKED"
            && int.TryParse(f[1], out var covered)
            && int.TryParse(f[2], out var passed)
            && int.TryParse(f[3], out var failed)
            ? new RecheckResult(covered, passed, failed,
                f.Length > 4 && int.TryParse(f[4], out var expected) ? expected : null)
            : null;
    }
}

/// <summary>Write side shared by every host that implements RECHECK: dump the second pass's
/// coverage to its own file (plus a .fail sidecar for diagnostics). Deliberately does NOT
/// write the .time/.budget sidecars — pass 1 owns the authoritative timings, and letting a
/// second set of durations through would re-derive every mutant's budget from a run whose
/// caches are already warm.</summary>
internal static class WorkerProtocol
{
    /// <summary>The encoding of every line and file the worker writes. Not the default UTF-8 of
    /// <see cref="StreamWriter"/> and <see cref="File"/>, which throws on a lone surrogate: a test's arguments and
    /// messages can hold one, and a throw there would kill the worker. This one writes a replacement character instead.
    /// Names and messages reach these writers escaped already (RunSink), so it is a backstop for what isn't.</summary>
    public static readonly System.Text.Encoding Utf8 = new System.Text.UTF8Encoding(
        encoderShouldEmitUTF8Identifier: false);

    /// <summary>A test name as one field of a tab-separated line (the coverage pass's <c>.names</c> file):
    /// backslash, tab and line breaks escaped. <see cref="TestNames.Unescape"/> reads it back.</summary>
    public static string EscapeName(string s) =>
        s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r");

    // Reply formatters — the one producer for each shape the Parse methods above read.
    public static string FormatReady(int cases, string? host = null, string? fallbackReason = null) =>
        $"READY {cases} PRG"
        + (host is null ? "" : " " + host)
        + (fallbackReason is null ? "" : "\t" + OneField(fallbackReason, MaxDetailChars));

    public static string FormatRes(int mutantId, int passed, int failed, bool cancelled,
        string? killedBy = null, string? detail = null, int carriedFrom = 0,
        double? runMs = null, double? testMs = null, string? messageHash = null, bool guardKill = false,
        int skipped = 0, int? passedTests = null, Reach reach = default, CleanReplayOutcome? cleanReplay = null,
        bool workerExiting = false) =>
        $"RES {mutantId} {passed} {failed} {(cancelled ? 1 : guardKill ? 2 : 0)} {carriedFrom}"
        + ResTail(runMs, testMs, messageHash, skipped, passedTests, reach, cleanReplay, workerExiting)
        + (killedBy is null && detail is null ? "" : $"\t{OneField(killedBy)}\t{OneField(detail, MaxDetailChars)}")
        + (Collisions.NameIn(detail) is { } collision ? "\t" + collision : "");

    // The optional positional fields after carriedFrom: each "-" when absent but a later one is present, and
    // the absent ones at the end left off.
    private static string ResTail(double? runMs, double? testMs, string? messageHash, int skipped, int? passedTests,
        Reach reach, CleanReplayOutcome? cleanReplay, bool workerExiting)
    {
        bool timed = runMs is not null && testMs is not null;
        string?[] fields =
        [
            timed ? FormattableString.Invariant($"{runMs:F1}") : null,
            timed ? FormattableString.Invariant($"{testMs:F1}") : null,
            messageHash,
            skipped > 0 ? skipped.ToString(CultureInfo.InvariantCulture) : null,
            passedTests?.ToString(CultureInfo.InvariantCulture),
            reach.Field,
            cleanReplay?.Field,
            workerExiting ? "X" : null,
        ];
        var last = Array.FindLastIndex(fields, f => f is not null);
        return string.Concat(fields.Take(last + 1).Select(f => " " + (f ?? "-")));
    }

    public static string FormatCovered(int mutantsCovered, int passed, int failed) =>
        $"COVERED {mutantsCovered} {passed} {failed}";
    public static string FormatRechecked(int mutantsCovered, int passed, int failed, int? expected = null) =>
        $"RECHECKED {mutantsCovered} {passed} {failed}{(expected is { } e ? $" {e}" : "")}";
    public static string FormatBind(int count, string assembly) => $"BIND {count} {assembly}";

    /// <summary>FNV-1a over the full failure message: short, stable between runs, and it loads nothing
    /// into the test process, where a crypto hash would pull in another assembly.</summary>
    public static string MessageHash(string message)
    {
        var hash = 14695981039346656037UL;
        foreach (var c in message)
        {
            hash = (hash ^ c) * 1099511628211UL;
        }

        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }

    /// <summary>The cap on a failure message carried in a reply: enough for the exception type
    /// and its first line, which is what tells one kill from another, without letting a test that
    /// dumps a whole object graph into its assertion bloat every line of the protocol.</summary>
    public const int MaxDetailChars = 300;

    /// <summary>Flatten free text into one tab-free, newline-free protocol field, truncated with an
    /// ellipsis past <paramref name="max"/> characters.</summary>
    public static string OneField(string? text, int max = int.MaxValue)
    {
        if (text is null)
        {
            return "";
        }

        var flat = text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        return flat.Length <= max ? flat : flat[..(max - 1)] + "…";
    }

    /// <summary>What follows the mutant id in a RUN's idle heartbeat, <c>PRG &lt;id&gt; idle</c>: no test is
    /// running (fixture set-up, teardown), which is no hang, but no test has started on its account either.</summary>
    public const string IdleBeat = "idle";

    /// <summary>What starts the line a RUN's watchdog writes as it ends the run on a test past that test's own budget,
    /// <c>OVS &lt;id&gt; &lt;uid&gt;</c>: which test it was, so a hard kill can be measured against that test's
    /// own time rather than the slowest of the covering set's.</summary>
    public const string OverstayPrefix = "OVS ";

    /// <summary>Writes <see cref="OverstayPrefix"/>'s line for <paramref name="uid"/>.</summary>
    public static void Overstay(TextWriter ipc, int mutantId, string uid)
    {
        lock (ipc)
        {
            ipc.WriteLine($"{OverstayPrefix}{mutantId.ToString(CultureInfo.InvariantCulture)} {OneField(uid)}");
        }
    }

    /// <summary>The test an <see cref="OverstayPrefix"/> line names, or null when the line is not one. A worker runs one
    /// RUN at a time, so the line is the current run's.</summary>
    public static string? ParseOverstay(string line)
    {
        if (!line.StartsWith(OverstayPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var space = line.IndexOf(' ', OverstayPrefix.Length);
        return space < 0 || space == line.Length - 1 ? null : line[(space + 1)..];
    }

    /// <summary>What starts the line a RUN's watchdog writes every <see cref="TicksMs"/>,
    /// <c>TCK &lt;id&gt; &lt;ms&gt; &lt;ticks&gt;</c>: how often the active mutant's code has run in the worker
    /// (<c>MutantContext.MutantTicks</c>) at the worker's own clock's <c>ms</c>, so the spin watch can tell a mutant that
    /// spins from a lane busy with the suite's own threads. Not progress: a hang that ticks is still a hang.</summary>
    public const string TicksPrefix = "TCK ";

    /// <summary>How often a RUN's watchdog writes <see cref="TicksPrefix"/>'s line: twice per spin-watch sample, so each
    /// sample reads a rate taken since the last.</summary>
    public const int TicksMs = 250;

    /// <summary>Writes <see cref="TicksPrefix"/>'s line.</summary>
    public static void Ticks(TextWriter ipc, int mutantId, long ms, long ticks)
    {
        lock (ipc)
        {
            ipc.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{TicksPrefix}{mutantId} {ms} {ticks}"));
        }
    }

    /// <summary>The mutant, clock and count a <see cref="TicksPrefix"/> line carries, or null when the line is not
    /// one.</summary>
    public static (int Mutant, long Ms, long Ticks)? ParseTicks(string line)
    {
        if (!line.StartsWith(TicksPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var f = line[TicksPrefix.Length..].Split(' ');
        return f.Length == 3
            && int.TryParse(f[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
            && long.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
            && long.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
            ? (id, ms, ticks)
            : null;
    }

    /// <summary>Throttled `PRG &lt;payload&gt;` heartbeat with an explicit payload and interval —
    /// the mutant-RUN flavour (payload = the mutant id, 200 ms) as opposed to the counting
    /// flavour below (payload = completed cases, 500 ms).</summary>
    public static void Heartbeat(TextWriter ipc, TimeProvider time, ref long lastMs, int payload, int minIntervalMs) =>
        Heartbeat(ipc, time, ref lastMs, payload.ToString(CultureInfo.InvariantCulture), minIntervalMs);

    /// <summary><see cref="Heartbeat(TextWriter, TimeProvider, ref long, int, int)"/> with any payload: the RUN's idle beat.</summary>
    public static void Heartbeat(TextWriter ipc, TimeProvider time, ref long lastMs, string payload, int minIntervalMs)
    {
        var now = Clock.NowMs(time);
        var seen = Interlocked.Read(ref lastMs);
        if (now - seen >= minIntervalMs && Interlocked.CompareExchange(ref lastMs, now, seen) == seen)
        {
            lock (ipc)
            {
                ipc.WriteLine($"PRG {payload}");
            }
        }
    }

    /// <summary>Throttled `PRG &lt;completed&gt;` heartbeat. The orchestrator's reader re-arms its silence
    /// limit only on these (<see cref="SuitePassReader"/>), so they are what tells a long pass from a
    /// hung one. They also drive the baseline progress bar.</summary>
    public static void Heartbeat(TextWriter ipc, TimeProvider time, ref long lastMs, ref int done)
    {
        var n = Interlocked.Increment(ref done);
        var now = Clock.NowMs(time);
        var seen = Interlocked.Read(ref lastMs);
        if (now - seen >= 500 && Interlocked.CompareExchange(ref lastMs, now, seen) == seen)
        {
            lock (ipc)
            {
                ipc.WriteLine($"PRG {n}");
            }
        }
    }

    /// <summary>The tests a RECHECKPART pass runs, one uid a line beside its coverage file.</summary>
    public static void WritePart(string file, IEnumerable<string> uids) => File.WriteAllLines(
        file + ".part",
        uids,
        Utf8);

    public static IReadOnlyList<string> ReadPart(string file) => File.ReadAllLines(file + ".part");

    /// <summary>The second pass's files: which mutants ran, the failures' details (<c>.fail</c>), and each failed
    /// test with the class its host gave it, if any (<c>.failed</c>, <c>RecheckLeak</c>).</summary>
    public static void WriteRecheck(string file, IReadOnlyCollection<string> failures,
        IReadOnlyCollection<string> failedUids, IReadOnlyDictionary<string, string>? classes)
    {
        using (var w = new StreamWriter(file, false, Utf8))
        {
            foreach (var (mid, uids) in MutantContext.Coverage)
            {
                w.WriteLine($"{mid}\t{string.Join("\t", uids)}");
            }
        }

        if (failures.Count > 0)
        {
            File.WriteAllLines(file + ".fail", failures, Utf8);
        }

        // Best-effort: without it the run only keeps its strong wording (RecheckLeak.Read), but a throw here would cost
        // the RECHECKED reply and turn a known failure into an inconclusive check.
        WriteFailed(file, failedUids, classes);
    }

    /// <summary>Each failed test with the class its host gave it, if any (<c>.failed</c>): the second pass's for
    /// <c>RecheckLeak</c>, the coverage pass's for what a red baseline's failures share
    /// (<c>BaselineFailures</c>). Best-effort: a file it can't write is left out, never half written.</summary>
    public static void WriteFailed(string file, IReadOnlyCollection<string> failedUids,
        IReadOnlyDictionary<string, string>? classes)
    {
        if (failedUids.Count > 0)
        {
            try
            {
                File.WriteAllLines(file + ".failed",
                    failedUids.Select(u => $"{u}\t{classes?.GetValueOrDefault(u)}"), Utf8);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                try
                {
                    File.Delete(file + ".failed");
                }
                catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}

/// <summary>How a quirk went, ordered by severity: a library loaded into two contexts reports its worst outcome.</summary>
internal enum QuirkOutcome
{
    Applied,
    Unsupported,
    Failed
}

/// <summary>What a worker's exit says to the parent.</summary>
internal static class WorkerExit
{
    /// <summary>A test overstayed its own budget and didn't observe the cooperative kill: a hang the worker inferred,
    /// not a crash.</summary>
    public const int Overstay = 87;

    /// <summary>The worker's last words when discovery came back empty, which the parent reads to say so plainly
    /// instead of "worker failed to start".</summary>
    public const string DiscoveredNoTests = "discovered 0 tests in ";

    /// <summary>The test runner gave no usable result for a reason that isn't the mutant's (it refused its arguments,
    /// or exited with a code the host can't read): the parent stops the run and says why instead of scoring a kill.
    /// </summary>
    public const int HostError = 86;

    /// <summary>What precedes the reason on the worker's stderr when it exits <see cref="HostError"/>.</summary>
    public const string HostErrorLine = "mutato-host-error: ";

    /// <summary>What the parent says when a worker exits <see cref="HostError"/>, with the reason it gave.</summary>
    public static string HostErrorRefusal(string? reason) =>
        "the test runner gave no usable result for a reason that isn't the mutant's, so the run stopped: "
        + (reason ?? "the worker gave no reason");
}
