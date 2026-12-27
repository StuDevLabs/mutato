using System.Diagnostics;
using Mutato.Cli.Build;
using Mutato.Cli.Coverage;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Setup;
using Mutato.Cli.Sweep;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.History;

/// <summary>The run history as this run reads it: the file, every mutant's key, the uids each known killer
/// resolves to here, and the commit the run started at, which its observations are recorded against.</summary>
internal sealed record LoadedHistory(string Path, RunHistory File, Dictionary<int, ulong> Keys,
    Dictionary<int, string[]> KnownKillers, string Commit)
{
    /// <summary>The known killers worth trying alone: not the ones that already failed to kill alone.</summary>
    public Dictionary<int, string[]> AloneKillers() => KnownKillers
        .Where(kv => !File.Entries[Keys[kv.Key]].KillerFailedAlone)
        .ToDictionary(kv => kv.Key, kv => kv.Value);
}

/// <summary>What reuse did this run: the verdicts it took from the history, the ones whose turn it was
/// to be re-checked instead, with what the history expected of them, and the survivors that run only the covering tests
/// they haven't survived yet, with those tests' uids.</summary>
internal sealed record ReuseOutcome(HashSet<int> Reused, int Survivors, int Hangs,
    Dictionary<int, HistoryVerdict> Rechecked, Dictionary<int, string[]> Narrowed);

/// <summary>The test assembly and its project references opened and indexed for code hashing, before any test display
/// names are looked up. Independent of the coverage pass, so it can run while that pass runs.</summary>
internal sealed record OpenedTestCode(TestCodeFingerprint? Code, string? Diagnostic, TimeSpan Elapsed);

/// <summary>What hashing a suite's covering tests produced, ready for the run's UI to note once awaited.</summary>
internal sealed record HashedTestCode(TestCodeFingerprint? Code, string? Diagnostic, TimeSpan Elapsed);

/// <summary>Reading the run history at the start of a run, taking the verdicts it allows, and writing back what the run
/// observed.</summary>
internal static class HistoryReuse
{
    /// <summary>Every mutant's history key, each target's keyed against its own directory (ADR 0002), less any key two
    /// targets share: a linked file at the same depth in both gives its mutants one key, and the entry under it can't
    /// say which target's verdict it is.</summary>
    public static Dictionary<int, ulong> KeysByTarget(
        IReadOnlyList<Mutant> catalog,
        IReadOnlyList<BuiltTarget> targets)
    {
        var byTarget = targets.Select((t, k) => MutantKeys.For(catalog.Where(
            m => BuiltTarget.IndexOf(targets, m.Id) == k),
            Path.GetDirectoryName(t.Project)!)).ToList();
        if (byTarget.Count == 1)
        {
            return byTarget[0];
        }

        var shared = byTarget.SelectMany(keys => keys.Values.Distinct()).GroupBy(key => key)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        return byTarget.SelectMany(keys => keys).Where(kv => !shared.Contains(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    /// <summary>Opens and indexes the test assembly and its project references without needing coverage data, so the
    /// work can overlap the coverage pass.</summary>
    public static OpenedTestCode OpenTestCode(string tests, IReadOnlyList<string> targetFileNames,
        string? testsProjectDir, TimeProvider time)
    {
        var began = time.GetTimestamp();
        var diag = new StringWriter();
        var code = TestCodeFingerprint.TryOpen(tests, targetFileNames, diag, testsProjectDir);
        var problem = diag.ToString().TrimEnd();
        return new OpenedTestCode(code, problem.Length > 0 ? problem : null, time.GetElapsedTime(began));
    }

    /// <summary>Hashes every covering test's code against an already opened <see cref="TestCodeFingerprint"/>.</summary>
    public static HashedTestCode HashTestNames(OpenedTestCode opened, CoverageData coverage, TimeProvider time)
    {
        if (opened.Code is not { } code)
        {
            return new HashedTestCode(null, opened.Diagnostic, opened.Elapsed);
        }

        var began = time.GetTimestamp();
        foreach (var name in coverage.CaseMs.Keys.Concat(coverage.Names.Uids).Distinct().Select(coverage.Names.NameOf)
            .Distinct(StringComparer.Ordinal))
        {
            code.Of(name);
        }
        return new HashedTestCode(code, opened.Diagnostic, opened.Elapsed + time.GetElapsedTime(began));
    }

    /// <summary>Reports what test-code hashing found on <paramref name="ui"/>, noting the wait when the work ran in the
    /// background.</summary>
    public static void NoteTestCode(HashedTestCode hashed, RunUi? ui, TimeSpan? wait = null)
    {
        if (ui is null)
        {
            return;
        }
        if (hashed.Diagnostic is { } problem)
        {
            ui.Note(problem);
        }
        if (hashed.Code is not { } code)
        {
            return;
        }

        var timing = wait is { } w
            ? $"{hashed.Elapsed.TotalSeconds:F1}s ({w.TotalSeconds:F1}s wait)"
            : $"{hashed.Elapsed.TotalSeconds:F1}s";
        ui.Note($"  history   : test code hashed in {timing} — {code.ByOwnCode:N0} test(s) by their own code, "
            + $"{code.ByAllCode:N0} by all the test code (a name not tied to one method)"
            + (code.Unreadable > 0
                ? $"; {code.Unreadable:N0} method(s) couldn't be read and are compared by their raw bytes"
                : ""));
    }

    /// <summary>Hashes every covering test's code once, so a reused verdict dies with an edit to a test and not
    /// only with a rename. Null when the test assembly can't be read.</summary>
    /// <param name="ui">Where to say what the hashing found; null to say nothing (a run with several targets hashes
    /// once per target and says it once).</param>
    public static TestCodeFingerprint? FingerprintTestCode(string tests, IReadOnlyList<string> targetFileNames,
        CoverageData coverage,
        RunUi? ui, string? testsProjectDir, TimeProvider time)
    {
        var hashed = HashTestNames(OpenTestCode(tests, targetFileNames, testsProjectDir, time), coverage, time);
        NoteTestCode(hashed, ui);
        return hashed.Code;
    }

    /// <summary>The history file as it is when the run starts; empty, after saying why, when it can't be read.
    /// </summary>
    public static RunHistory Read(string path, RunUi ui)
    {
        var diag = new StringWriter();
        var file = RunHistory.Load(path, diag);
        if (diag.ToString().TrimEnd() is { Length: > 0 } problem)
        {
            ui.Note(problem);
        }
        return file;
    }

    public static LoadedHistory Load(string path, RunHistory file, Dictionary<int, ulong> keys, RunPlan plan,
        IReadOnlyList<Mutant> catalog, CoverageData coverage, RunUi ui)
    {
        var projectDir = Path.GetDirectoryName(plan.Project)!;
        var known = new Dictionary<int, string[]>();
        foreach (var m in catalog)
        {
            if (keys.TryGetValue(m.Id, out var key) && file.Entries.TryGetValue(key, out var e)
                && e is { Verdict: HistoryVerdict.Killed, Killer: { } name }
                && coverage.Names.Resolve(name, coverage.Map.GetValueOrDefault(m.Id)) is { Length: > 0 } uids)
            {
                known[m.Id] = uids;
            }
        }
        if (file.Entries.Count > 0)
        {
            ui.Note($"  history   : {HistoryStore.Display(path)} — last run's killer runs first for "
                + $"{known.Count} of {catalog.Count} mutants · --no-history ignores it");
        }
        return new LoadedHistory(path, file, keys, known, HistoryStore.HeadCommit(projectDir));
    }

    /// <summary>Takes from the history every verdict <see cref="RunHistory.CanReuse"/> allows, and leaves the rest to be
    /// run: those not reusable, and the slice whose <see cref="RunHistory.RecheckTurn"/> it is, which runs as usual and
    /// is compared with the history when the run ends. <paramref name="decisionOf"/> is how this run decides a mutant,
    /// for its entry to be checked against: a survivor's entry by every suite that would run it (ADR 0002).
    /// <paramref name="leftToRun"/> is which covering tests a survivor hasn't survived yet, null when only its whole key
    /// can say (<see cref="SuiteHistory.LeftToRun"/>). With none left it is reused; with some it still runs, on those alone
    /// where they can decide it and it isn't its turn to be re-checked, on all of them otherwise.</summary>
    public static ReuseOutcome Reuse(LoadedHistory history, List<Mutant> warmCovered, List<Mutant> cold,
        Func<Mutant, HistoryEntry, SuiteDecision> decisionOf,
        Func<Mutant, HistoryEntry, SuiteDecision, SurvivorTests?> leftToRun, int timeoutSec, VerdictLedger ledger, RunUi ui,
        int today)
    {
        var reused = new HashSet<int>();
        var rechecked = new Dictionary<int, HistoryVerdict>();
        var narrowed = new Dictionary<int, string[]>();
        int survivors = 0, hangs = 0, due = 0, oldest = 0;
        long left = 0, covering = 0;
        foreach (var m in warmCovered.Concat(cold))
        {
            if (!history.Keys.TryGetValue(m.Id, out var key) || !history.File.Entries.TryGetValue(key, out var e))
            {
                continue;
            }
            var d = decisionOf(m, e);
            var tests = leftToRun(m, e, d);
            if (tests is { Tests.Length: > 0 } some)
            {
                if (some.MayNarrow && some.Tests.Length < some.Covering && !history.File.RecheckTurn(key, e))
                {
                    narrowed[m.Id] = some.Tests;
                    left += some.Tests.Length;
                    covering += some.Covering;
                }
                continue;
            }
            if (tests is null && !history.File.CanReuse(
                    e,
                    d.Covering,
                    d.Route,
                    d.Host,
                    d.Suite,
                    timeoutSec,
                    d.Setup,
                    d.Setups))
            {
                continue;
            }

            if (history.File.RecheckTurn(key, e))
            {
                rechecked[m.Id] = e.Verdict;
                continue;
            }

            if (e.Verdict == HistoryVerdict.Survived)
            {
                ledger.Record(m.Id, MutantStatus.Survived,
                    reason: "reused from the run history: it survived every test that covers it now, and their code and its member's are unchanged");
                survivors++;
            }
            else
            {
                ledger.Record(m.Id, MutantStatus.Killed,
                    inferredReason: $"reused from the run history: it hung in each of the last {e.Streak} runs"
                        + (e.Streak >= RunHistory.HangStreakToReuse
                            ? ""
                            : e.HangOverrun >= HistoryEntry.MaxOverrun
                                ? ", each time crashing the test process or far past its tests' own time"
                                : $", each time at least {e.HangOverrun}x its tests' own time")
                        + ", and its member's code and covering tests are unchanged");
                hangs++;
            }
            reused.Add(m.Id);
            if (RunHistory.DueRefresh(e, today))
            {
                due++;
                oldest = Math.Max(oldest, today - e.SeenDay);
            }
        }
        warmCovered.RemoveAll(m => reused.Contains(m.Id));
        cold.RemoveAll(m => reused.Contains(m.Id));
        if (reused.Count > 0)
        {
            ui.Note($"  history   : {survivors} survivor(s) and {hangs} hang(s) reused, not re-run: same code in their members, and "
                + $"no new or changed covering test; {rechecked.Count} more re-checked this run · kills are always re-run, and "
                + "without --reuse everything is");
        }
        if (narrowed.Count > 0)
        {
            ui.Note($"  history   : {narrowed.Count} survivor(s) run only their new or changed covering tests, {left:N0} of "
                + $"{covering:N0} test runs: they survived the rest before");
        }
        if (due > 0)
        {
            ui.Note($"  history   : {due} reused verdict(s) last ran over {RunHistory.RefreshDays} days ago (oldest {oldest} days). "
                + "Reuse can't see package versions or files the tests read; a periodic run without --reuse refreshes them all");
        }
        return new ReuseOutcome(reused, survivors, hangs, rechecked, narrowed);
    }

    /// <summary>What this run's second unmutated pass tells the history, or null when it has nothing to say: no
    /// pass, no build fingerprint, or an answer taken from the history. A pass that was asked for and never answered
    /// restarts the build's clean streak, and so does a clean one whose first-touch mutants can't all be keyed, since
    /// the answer would then name too few.</summary>
    /// <param name="mutants">The mutants the pass answers for, when it ran only the tests that reach them.</param>
    public static RecheckObservation? ObserveRecheck(ulong? build, IReadOnlySet<int>? mutants, FirstTouchScan scan, bool unanswered,
        IReadOnlyDictionary<int, ulong> keys, string host, string setup)
    {
        if (build is not { } b)
        {
            return null;
        }

        RecheckAnswer? answer = unanswered ? RecheckAnswer.NoAnswer : scan.Answer;
        if (answer is not { } a)
        {
            return null;
        }

        var firstTouch = new List<ulong>();
        if (a == RecheckAnswer.Clean)
        {
            foreach (var id in scan.AllFirstTouch)
            {
                if (!keys.TryGetValue(id, out var key))
                {
                    a = RecheckAnswer.NoAnswer;
                    firstTouch.Clear();
                    break;
                }
                firstTouch.Add(key);
            }
        }
        return new RecheckObservation(b, VerdictEpoch.Engine, host, setup, a, firstTouch, mutants);
    }

    /// <summary>What this run observed of each mutant, for the history (see <see cref="Save"/>). A reused verdict
    /// wasn't observed, so its record carries over as it was. <paramref name="firstTouchOf"/> gives the first-touch mark
    /// of a mutant this run's pass or an earlier run's found first-touch only. A mutant in
    /// <paramref name="wentCold"/> went on from a fresh read to a cold full-suite run, so it is recorded as a cold verdict
    /// (<see cref="RunHistory.ObservedAs"/>). <paramref name="testsOf"/> gives the tests a warm survivor has survived, all
    /// of those covering it, also for one in <paramref name="narrowed"/>, which ran only the ones it hadn't: its record
    /// keeps when it last ran them all.</summary>
    public static Dictionary<ulong, (Mutant Mutant, HistoryEntry Entry)> ObserveVerdicts(LoadedHistory history,
        IReadOnlyList<Mutant> catalog, RunOutcome outcome, TestNames names, IReadOnlyDictionary<int, HistoryRoute> routeOf,
        Func<Mutant, uint> coveringOf, IReadOnlyDictionary<int, byte> missedAlone, IReadOnlySet<int> reused,
        Func<Mutant, uint?> firstTouchOf, IReadOnlySet<int> wentCold, Func<Mutant, uint> coldCoveringOf,
        IReadOnlySet<int> unread, IReadOnlySet<int>? unnamedKills = null, Func<Mutant, TestSet?>? testsOf = null,
        IReadOnlySet<int>? narrowed = null)
    {
        var observed = new Dictionary<ulong, (Mutant, HistoryEntry)>();
        foreach (var m in catalog)
        {
            if (m.IsData || !history.Keys.TryGetValue(m.Id, out var key))
            {
                continue;
            }

            if (reused.Contains(m.Id))
            {
                continue;
            }

            var before = history.File.Entries.GetValueOrDefault(key);

            var v = outcome.Of(m);
            if (v.Unconfirmed)
            {
                // No reading either way: what earlier runs confirmed still stands, its flips included, and a mutant they
                // never read stays unread.
                continue;
            }

            var (route, covering) = RunHistory.ObservedAs(routeOf.GetValueOrDefault(m.Id), coveringOf(m),
                wentCold.Contains(m.Id), coldCoveringOf(m));
            HistoryEntry now;
            // Rests on tests outside its covering key, so an edit to one wouldn't tell: no test is kept for it, and no hang.
            var unnamed = unnamedKills?.Contains(m.Id) == true;
            if (!unnamed && (v.Status == MutantStatus.Timeout || (v.Status == MutantStatus.Killed && v.Inferred)))
            {
                now = new HistoryEntry(HistoryVerdict.Hung, Route: route, Covering: covering,
                    HangOverrun: v.Overrun);
            }
            else if (v.Status is MutantStatus.Killed or MutantStatus.Timeout)
            {
                // A warm kill decided with the clean replay off names no test: nothing checked that the worker didn't
                // cause it, so a later run must neither reuse it nor skip its replay.
                uint? killer = v.KilledBy is { } uid && (WarmSweep.CleanReplayOn || route != HistoryRoute.Warm)
                    && !unnamed
                    ? RunHistory.NameHash(names.NameOf(uid))
                    : null;
                // A killer that didn't kill alone stays marked until another test takes its place: a new killer hasn't
                // been tried alone yet.
                var failedAlone = killer is not null && before?.Killer == killer
                    && (missedAlone.ContainsKey(m.Id) || before.KillerFailedAlone);
                now = new HistoryEntry(
                    HistoryVerdict.Killed,
                    killer,
                    route,
                    covering,
                    KillerFailedAlone: failedAlone);
            }
            else if (v.Status == MutantStatus.Survived)
            {
                // Decided with the unreached recheck or the first-touch read off, where it would have been
                // read again: it tested nothing, and a survivor is reused on sight.
                if (unread.Contains(m.Id))
                {
                    continue;
                }
                var tests = route == HistoryRoute.Warm ? testsOf?.Invoke(m) : null;
                now = new HistoryEntry(HistoryVerdict.Survived, Route: route, Covering: covering, Tests: tests,
                    Member: tests is null ? null : RunHistory.MemberKey(m.MemberHash))
                {
                    Narrowed = narrowed?.Contains(m.Id) == true,
                };
            }
            else
            {
                continue;
            }
            observed[key] = (m, now with { FirstTouch = firstTouchOf(m) });
        }
        return observed;
    }

    /// <summary>The verdicts this run moved between survived and killed since the history last saw them, with nothing
    /// that decides them changed (<see cref="RunHistory.IsFlip"/>): one of the two runs is wrong, and which one only a
    /// look at the mutant tells. A first run's false kills from a worker's leftovers show up here on the second.
    /// </summary>
    public static void NoteChangedVerdicts(RunUi ui, LoadedHistory history,
        IReadOnlyDictionary<ulong, (Mutant Mutant, HistoryEntry Entry)> observed, HistorySource source)
    {
        var changed = observed
            .Where(kv => history.File.Entries.TryGetValue(kv.Key, out var before)
                && RunHistory.IsFlip(before, kv.Value.Entry with { Source = kv.Value.Entry.Source ?? source }))
            .Select(kv => kv.Value)
            .OrderBy(x => x.Mutant.Location, StringComparer.Ordinal)
            .ToList();
        if (changed.Count == 0)
        {
            return;
        }

        var nowSurvived = changed.Count(x => x.Entry.Verdict == HistoryVerdict.Survived);
        ui.Note($"  history   : {changed.Count} verdict(s) changed since last run with the same code and tests "
            + $"({nowSurvived} killed then, survived now; {changed.Count - nowSurvived} survived then, killed now). "
            + "One of the two runs got each wrong: a flaky test, or state an earlier mutant left in a worker:");
        foreach (var (m, e) in changed.Take(10))
        {
            ui.Note($"      #{m.Id,-5} {m.Location,-32} "
                + (e.Verdict == HistoryVerdict.Survived ? "Killed → Survived" : "Survived → Killed")
                + $"   ({m.Operator})");
        }
        if (changed.Count > 10)
        {
            ui.Note($"      … and {changed.Count - 10} more");
        }
    }

    /// <summary>Writes this run's observations back, merged into the file as it is now (see <see cref="HistoryStore.Save"/>).
    /// Only what this run observed is recorded; nothing it didn't see is dropped, since another worktree's branch may
    /// still have it. A run's test selection is part of its setup (<see cref="RunHistory.SetupOf"/>), so a survivor of
    /// some of the suite is reused only by a run with the same selection.</summary>
    public static void Save(RunUi ui, LoadedHistory history,
        IReadOnlyDictionary<ulong, (Mutant Mutant, HistoryEntry Entry)> observed, HistorySource source,
        IReadOnlyList<SuiteObservation> suites, IReadOnlyDictionary<ulong, uint> firstTouchKeys,
        IReadOnlyDictionary<ulong, uint> reusedMarks, TimeProvider time)
    {
        try
        {
            if (HistoryStore.Save(history.Path, observed.ToDictionary(kv => kv.Key, kv => kv.Value.Entry), source, time,
                    Out.Errors, suites, firstTouchKeys, reusedMarks) is { } next)
            {
                // Through the UI's report tail, so an interactive run files it with the run's other notes.
                ui.Report($"  history   {next.Entries.Count} mutant(s) → {HistoryStore.Display(history.Path)}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Out.Warn($"  ! history not written to {history.Path}: {e.Message}");
        }
    }
}
