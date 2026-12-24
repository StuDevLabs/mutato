using System.Diagnostics;
using Mutato.Cli.Build;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Records;
using Mutato.Cli.Setup;
using Mutato.Cli.Sweep;

namespace Mutato.Cli.Coverage;

/// <summary>The first-touch scan resolved from an overlapped second unmutated pass, before its routes and notes are
/// applied on the sweep's thread.</summary>
internal sealed record ResolvedRecheck(
    RecheckOutcome Outcome,
    BaselineOutcomeView View,
    FirstTouchScan Scan,
    IReadOnlyList<Mutant> ReroutedCold);

/// <summary>
/// One suite's coverage pass and what follows from it before anything runs (ADR 0002): the baseline and the gates it
/// must pass, which tests cover each mutant, the lanes memory allows, and where each mutant is read
/// (<see cref="SuiteRoutes"/>). <see cref="CoverAsync"/> runs the pass, then <see cref="RouteAsync"/> routes from it.
/// </summary>
internal sealed class SuiteCoverage(Suite suite, SuiteHistory history)
{
    private List<Mutant> preFirstTouchWarm = [];
    private List<Mutant> preFirstTouchCold = [];
    private ResolvedRecheck? resolvedRecheck;
    private readonly Lock recheckLock = new();

    public BaselineOutcome Baseline
    {
        get; private set;
    } = null!;
    public PendingRecheck? PendingRecheck => Baseline?.PendingRecheck;
    public BaselineOutcomeView RecheckView
    {
        get; private set;
    } = null!;
    /// <summary>Which tests cover each mutant, once <see cref="Route"/> has loaded it.</summary>
    public CoverageData Data
    {
        get; private set;
    } = null!;
    public MemoryRecord? MemoryRemembered
    {
        get; private set;
    }
    public MemoryPlan Memory
    {
        get; private set;
    } = null!;
    public LaneGrowth? Growth
    {
        get; private set;
    }
    public ColdBudget ColdBudget
    {
        get; private set;
    }
    /// <summary>Where this suite reads each mutant, once <see cref="Route"/> has run.</summary>
    public SuiteRoutes Routes
    {
        get; private set;
    } = SuiteRoutes.None();
    public bool RecheckUnanswered
    {
        get; private set;
    }
    /// <summary>The run's clock when routing finished.</summary>
    public TimeSpan TCoverage
    {
        get; private set;
    }

    public List<Mutant> Warm => Routes.Warm;
    public List<Mutant> Cold => Routes.Cold;
    public List<Mutant> WarmCovered => Routes.WarmCovered;
    public List<Mutant> WarmFirst => Routes.WarmFirst;
    public List<Mutant> OffFlow => Routes.OffFlow;
    public FirstTouchScan FirstTouch => Routes.FirstTouch;
    public HashSet<int> TypeInitFirst => Routes.TypeInitFirst;
    public Dictionary<int, HistoryRoute> RouteOf => Routes.RouteOf;
    public int NoCoverage => Routes.NoCoverage;
    /// <summary>The mutants this suite's sweep would run as routed, before anything is reused or dropped: what a
    /// survivor's history entry records as decided by it.</summary>
    public HashSet<int> Runs => Routes.Runs;

    /// <summary>The coverage pass (one worker): baseline + which tests cover each mutant, and the gates a baseline
    /// must pass before anything is scored against it. Null when the run goes on (under --baseline-only, to
    /// <see cref="ReportBaselineOnly"/>; for a suite the selection leaves nothing, <see cref="Suite.Skipped"/>);
    /// otherwise the exit code it ends with, after saying why.</summary>
    /// <param name="mutants">The run's mutants, which a run of part of the target checks its second pass against.</param>
    public async Task<int?> CoverAsync(RunUi ui, Activity? run, AbortSignal abort, IReadOnlyList<Mutant> mutants,
        bool overlapRecheck = false)
    {
        var plan = suite.Plan;
        // --baseline-only asks about the suite, whatever part of the target it is given.
        var scored = plan.ScopesMutants && !plan.BaselineOnly ? mutants.Select(m => m.Id).ToHashSet() : null;
        // A red baseline stays red on every host. Retrying it on another host would only hide a test
        // that is flaky or depends on parallel timing, and the mutant runs would meet that test again.
        if (await SuiteBaseline.RunAsync(suite.Pool, ui, suite.TestDir, plan.Recheck, run, attempt: 1,
                history.RememberedRecheck(scored), (plan.TestsProject, plan.Selection), scored, abort.Token,
                overlapRecheck) is not { } baseline)
        {
            if (!abort.Aborted)
            {
                return 1;
            }
            await ui.StopAsync();
            SetupLog.Refuse($"aborted ({abort.Why}) during the coverage pass — no mutants were scored.");
            return 130;
        }
        if (abort.Aborted)
        {
            baseline.PendingRecheck?.Cancel();
            await ui.StopAsync();
            SetupLog.Refuse($"aborted ({abort.Why}) after the baseline — no mutants were scored.");
            return 130;
        }
        // "Green" means the suite ran and nothing failed — a baseline that ran NO tests is not
        // green, it is unmeasured, and the gate below refuses it before it can score.
        ui.BaselineResult(baseline.Failed == 0 && baseline.Passed > 0, baseline.Passed, baseline.Failed,
            baseline.Cases);
        // Said once, plainly: mutato changed how a test library behaves inside its own hosts.
        foreach (var q in baseline.Quirks.Where(q => q.Outcome == QuirkOutcome.Applied))
        {
            ui.Note(
                $"  quirks    : {q.Detail} — snapshot-name uniqueness check relaxed so warm lanes can rerun tests");
        }
        // Before anything is scheduled, and before --baseline-only returns: a suite that cannot be
        // run twice in one process makes every warm verdict suspect, which is worth knowing whether
        // or not this run goes on to mutate anything. When the pass overlaps the sweep, its findings
        // are reported and reconciled once it completes.
        Baseline = baseline;
        if (baseline.PendingRecheck is { } pending)
        {
            RecheckView = new BaselineOutcomeView(baseline.Passed, null, null, baseline.RememberedRecheck, null,
                baseline.RecheckScope);
            ui.RecheckStarted(pending.StartLine, overlapped: true);
        }
        else
        {
            RecheckView = new BaselineOutcomeView(baseline.Passed, baseline.Recheck, baseline.RecheckFile,
                baseline.RememberedRecheck,
                RecheckLeak.Read(baseline.Passed, baseline.Recheck, baseline.RecheckFile, baseline.CovFile),
                baseline.RecheckScope);
            RecheckLeak.Discard(baseline.RecheckFile);
            FirstTouchScan.ReportIdempotence(ui, RecheckView);
        }

        // A baseline that ran NO tests must not green anything. The red gate below only
        // tests for failures, and 0 passed / 0 failed is not red — so a host that mis-parses its
        // arguments, a filter that matches nothing, or an adapter that fails discovery quietly
        // would all sail through to a published score. The engine refuses to say rather than fabricate:
        // abort, naming the host and the
        // filter so the cause is visible. --baseline-only reports it as a failure too — its
        // whole job is "would a real run be trustworthy?", and the answer here is no.
        if (baseline.Passed == 0 && baseline.Failed == 0)
        {
            // One suite of several that the selection leaves nothing in is passed by, and said (ADR 0002); a
            // selection that leaves nothing in any is refused once every suite has had its pass.
            if (suite.Several && plan.Selection is { } selection)
            {
                suite.Skip(ui, $"{selection.Describe()} leaves it no test to run (or its host found none)");
                return null;
            }
            return await RefuseEmptyBaselineAsync(suite, ui, abort);
        }

        // A red baseline poisons every verdict downstream (a mutant "killed" by a test that
        // fails anyway proves nothing) — stop here instead of reporting unreliable numbers.
        if (baseline.Failed != 0 && !plan.BaselineOnly)
        {
            await ui.StopAsync();
            List<string> said =
            [
                $"baseline NOT green{(suite.Several ? $" in {suite.Name}" : "")}: {baseline.Passed} passed, {baseline.Failed} failed — aborting, mutation verdicts against a failing suite are meaningless.",
            ];
            if (File.Exists(baseline.CovFile + ".fail"))
            {
                said.Add("first failures:");
                said.AddRange(File.ReadLines(baseline.CovFile + ".fail").Take(10).Select(l => "  " + l));
            }
            said.AddRange(ExplainFailures(baseline, named: 10));
            if (InjectedCodeHintIn(baseline.CovFile + ".fail") is { } injected)
            {
                said.Add(injected);
            }
            if (SuiteBuild.ConfigurationHint(plan.Bt.Configuration, suite.ReachesOptimized) is { } hint)
            {
                said.Add(hint);
            }
            if (Precompile.RedBaselineHint(suite.Precompiled) is { } precompiled)
            {
                said.Add(precompiled);
            }
            // Last, so it is what the user reads: what they can do about it. The run never does it for them.
            said.AddRange(SuiteBaseline.RedChoices(suite.Name, baseline.Failed,
                BaselineFailures.ReadFailed(baseline.CovFile), suite.Several, suite.Precompiled > 0));
            SetupLog.Refuse(string.Join(Environment.NewLine, said));
            return 1;
        }
        return null;
    }

    private static string? InjectedCodeHintIn(string failFile) =>
        File.Exists(failFile) ? SuiteBaseline.InjectedCodeHint(File.ReadLines(failFile)) : null;

    /// <summary>A baseline that ran no tests, refused: the run stops with 1.</summary>
    public static async Task<int> RefuseEmptyBaselineAsync(Suite suite, RunUi ui, AbortSignal abort)
    {
        await ui.StopAsync();
        SetupLog.Refuse(
            $"baseline ran NO tests (host: {(suite.EffHost.Length > 0 ? suite.EffHost : "not settled")}, test selection: {suite.Plan.Selection?.Describe() ?? "<none>"}) — aborting; "
            + "a suite that did not run cannot green a baseline." + Environment.NewLine
            + "check that the host can discover this suite (try --host mtp, or --host vstest) and that any --test-class "
            + "and --exclude-test-class leave a class with tests; --baseline-only re-checks without mutating.");
        // Turn that "check…" into an answer: ask the suite's own runner, over server mode,
        // whether IT can see any tests. Discovery only, and it binds no platform type, so it
        // separates "mutato's host did not bind this suite" from "this suite has no tests" —
        // the one distinction the empty baseline cannot make on its own.
        await ServerModeProbe.ReportAsync(suite.Tests, suite.TestDir, ServerModeProbe.Refusal.EmptyBaseline,
            suite.Plan.Time, abort.Token, suite.Plan.Selection);
        return 1;
    }

    /// <summary>Whether this suite's coverage pass saw no test reach any mutant: read from the pass's coverage
    /// file when <see cref="Route"/> hasn't loaded it (--baseline-only).</summary>
    public bool ReachedNothing => Data is { } routed ? routed.ReachedNothing
        : !File.Exists(Baseline.CovFile) || CoverageMap.Load(Baseline.CovFile).ReachedNothing;

    /// <summary>A green baseline whose coverage pass reached no mutant in any target, refused. The run can't tell an
    /// adapter that runs the tests out of process from tests that never call into the target, so the message names
    /// both.</summary>
    public static async Task RefuseReachedNothingAsync(RunUi ui, IReadOnlyList<BuiltTarget> targets,
        IReadOnlyList<(Suite Suite, SuiteCoverage Coverage)> suites)
    {
        RunReporter.Current?.Problem(RunProblem.BaselineReachedNothing);
        await ui.StopAsync();
        SetupLog.Refuse(ReachedNothingMessage(
            targets.Select(t => Path.GetFileName(t.Project)).ToList(),
            suites.Select(s => s.Suite.Name).ToList(),
            suites.Sum(s => s.Coverage.Baseline.Passed)));
    }

    /// <summary>The words of <see cref="RefuseReachedNothingAsync"/>: what the run saw, then what to check.</summary>
    internal static string ReachedNothingMessage(
        IReadOnlyList<string> targets,
        IReadOnlyList<string> suites,
        int passed)
    {
        var what = string.Join(", ", targets);
        return $"baseline green ({passed} tests in {string.Join(", ", suites)}), but no test reached any mutant in "
            + $"{what} — aborting; every mutant would score NoCoverage, and a 0% score would say only that the run never "
            + "saw the code run." + Environment.NewLine
            + "check that the suite's test adapter doesn't run the tests out of process (one that starts the test "
            + "assembly as a child process of its own, as Fixie's does, hides every test from mutato), and that the tests "
            + $"call into {what}; --baseline-only re-checks without mutating.";
    }

    /// <summary>--baseline-only, once every suite has had its pass and the UI has stopped: what this suite's baseline
    /// found. A red one is no trustworthy result.</summary>
    public void ReportBaselineOnly()
    {
        var baseline = Baseline;
        if (File.Exists(baseline.CovFile + ".fail"))
        {
            // No cause named: a red baseline can be the suite's own failure, the instrumented build, or mutato's
            // in-process host, and telling them apart needs a run without mutato.
            Out.Say(suite.Several
                ? $"  first baseline failures in {suite.Name} (from the suite itself, or mutato's instrumentation or host; `dotnet test` tells them apart):"
                : "  first baseline failures (from the suite itself, or mutato's instrumentation or host; `dotnet test` tells them apart):");
            foreach (var l in File.ReadLines(baseline.CovFile + ".fail").Take(15))
            {
                Out.Say("    " + l);
            }
        }
        if (InjectedCodeHintIn(baseline.CovFile + ".fail") is { } injected)
        {
            Out.Say("  " + injected);
        }
        if (baseline.Failed != 0)
        {
            foreach (var l in ExplainFailures(baseline, named: 15))
            {
                Out.Say(l);
            }
        }
        if (baseline.Failed != 0 && SuiteBuild.ConfigurationHint(
                suite.Plan.Bt.Configuration,
                suite.ReachesOptimized) is { } hint)
        {
            Out.Say("  " + hint);
        }
        if (baseline.Failed != 0 && Precompile.RedBaselineHint(suite.Precompiled) is { } precompiled)
        {
            Out.Say("  " + precompiled);
        }
        // The folder lines the sweep would have said: none follows (--baseline-only, doctor --run).
        foreach (var line in new[] { suite.FolderWritesLine(), suite.CopyFailureLine() })
        {
            if (line is not null)
            {
                Out.Say(line);
            }
        }
    }

    /// <summary>What a red baseline's failures share, and a bin/&lt;config&gt;/ path they name that mutato built
    /// elsewhere, for the report that lists the first <paramref name="named"/> of them.</summary>
    private List<string> ExplainFailures(BaselineOutcome baseline, int named) =>
        BaselineFailures.Explain(baseline.CovFile, baseline.Failed, named, suite.Plan.Bt.Configuration,
            Environment.CurrentDirectory, suite.Plan.TestsProject, suite.Plan.Bt.Isolated, suite.TestDir);

    /// <summary>The coverage pass in brief, for `mutato doctor --run`: its counts, cost and each case's time.</summary>
    public BaselineDigest Digest()
    {
        var baseline = Baseline;
        var coverage = File.Exists(baseline.CovFile) ? CoverageMap.Load(baseline.CovFile) : null;
        var cases = coverage is null
            ? []
            : coverage.CaseMs
                .Select(
                    kv => new CaseTime(
                        coverage.ReportNameOf(kv.Key),
                        WarmTimeShare.ClassOf(kv.Key, coverage),
                        kv.Value))
                .ToList();
        bool? idempotent = baseline.Recheck is not { Unsupported: false } r
            ? null
            : r.Reproduced(baseline.Passed);
        return new BaselineDigest(
            suite.Name.Length > 0 ? suite.Name : Path.GetFileNameWithoutExtension(suite.Tests),
            baseline.Passed,
            baseline.Failed,
            baseline.SuiteWallMs,
            baseline.SuiteCpu,
            baseline.FirstPassPeakBytes,
            cases,
            idempotent);
    }

    /// <summary>What the coverage pass decides before anything runs: the lanes memory allows, which mutants go
    /// cold, warm, warm-first or off-flow, and which no test covers (recorded NoCoverage). Reads this suite's view
    /// of the run history (<paramref name="historyFile"/>, keyed by <paramref name="historyKeys"/>).</summary>
    public async Task RouteAsync(RunUi ui, IReadOnlyList<Mutant> catalog, RunHistory? historyFile,
        Dictionary<int, ulong>? historyKeys, long runBegan, bool aborted = false)
    {
        var baseline = Baseline;
        Data = CoverageMap.Load(baseline.CovFile);
        var coverage = Data;
        // The lanes and cold runs memory has room for: fewer lanes where a test process grows too far for the
        // run's own concurrency to fit. Sized here, before anything reads the lane count; said with the slow-test
        // note, last before the sweep.
        MemoryRemembered = historyFile?.Memory.FirstOrDefault(r => r.Setup == history.HistorySetup);
        Memory = MemoryPlan.Size(suite.Plan.Workers, suite.Plan.WorkersSet, MemoryLimit.Bytes, Environment.WorkingSet,
            baseline.FirstPassPeakBytes, MemoryRemembered);
        if (Memory.Capped)
        {
            suite.HoldLanes(Memory.Lanes);
        }
        var plan = suite.Plan;
        // Left to the default, the warm sweep may grow past physical cores when the suite mostly waits
        // (LaneSizing). Cold runs keep the count they had: the ones held only to the memory limit follow
        // physical cores, so more lanes can't take them past the memory the run has. Not where memory already holds
        // the lanes below that count.
        if (!plan.WorkersSet && !Memory.Heavy && LaneSizing.CpuTarget(plan.Workers, CpuTopology.PhysicalCores(),
                Environment.ProcessorCount,
                baseline.SuiteCpu, TimeSpan.FromMilliseconds(baseline.SuiteWallMs)) is var target && target > plan.Workers)
        {
            var startLanes = LaneSizing.InitialLanes(plan.Workers, target, Memory.LaneBytes, plan.Workers,
                Memory.ColdBytes, Memory.OwnBytes, Memory.BudgetBytes);
            Growth = new LaneGrowth(target, plan.Workers, Memory.BudgetBytes, StartLanes: startLanes);
            var busy = baseline.SuiteCpu / TimeSpan.FromMilliseconds(baseline.SuiteWallMs);
            ui.Note(startLanes >= target
                ? $"  lanes     : {startLanes} warm lanes, from {plan.Workers}: the coverage pass kept {busy:F2} core(s) busy, so its tests mostly wait · -w sets a count"
                : $"  lanes     : up to {target} warm lanes, starting at {startLanes} (from {plan.Workers}), as memory allows: the coverage pass kept "
                    + $"{busy:F2} core(s) busy, so its tests mostly wait · -w sets a count");
        }
        if (coverage.CaseEnvelope.Count > 0)
        {
            ui.Note($"  envelope guard armed: {coverage.CaseEnvelope.Count} tests declared a baseline operation size (max {coverage.CaseEnvelope.Values.Max():F0})"
                + (coverage.CaseEnvelope.Count <= 3
                    ? $" [{string.Join(" | ", coverage.CaseEnvelope.Keys.Select(k => k.Length > 60 ? k[..60] : k))}]"
                    : ""));
        }

        // The run history: what earlier runs learned about each mutant. Read before routing, whose first-touch
        // scan takes the marks earlier runs left.
        await history.ReadAsync(baseline, coverage, catalog, historyFile, historyKeys, ui);

        ColdBudget = ColdBudget.For(baseline.SuiteWallMs);
        var pendingAborted = false;
        // If an overlapped recheck already finished while coverage and history were loading, fold it in now so
        // routing has its final answer before the sweep starts.
        if (baseline.PendingRecheck is { IsCompleted: true } finished)
        {
            var outcome = await finished.Completion;
            pendingAborted = (aborted || outcome.Aborted) && outcome.Recheck is null;
            baseline = ApplyPendingBeforeRoute(outcome, ui);
        }
        Routes = SuiteRoutes.Route(catalog, coverage, suite.Several, RecheckView, plan.Workers,
            ColdBudget.EstimatedRunMs, history.RememberedFirstTouch, history.MarkedFirstTouch,
            typeInitFirst: EnvKnobs.TypeInitFirst.Value != "0", ui, suite.Ledger);
        if (baseline.PendingRecheck is not null)
        {
            // Snapshot the pre-first-touch warm/cold split so the scan runs against the exact same sets when the
            // background pass finishes.
            preFirstTouchWarm = Routes.Warm.ToList();
            preFirstTouchCold = Routes.Cold.ToList();
        }
        history.Routed(Routes);
        RecheckUnanswered = baseline.PendingRecheck is null && !pendingAborted
            && IsRecheckUnanswered(baseline, plan, FirstTouch);
        if (RecheckUnanswered)
        {
            // Requested but no reply: the worker died or hung on the second pass.
            // Silence here would read as "checked, all fine" — the one thing it must not.
            ui.Note(
                "  ! --recheck: the second unmutated pass did not complete — no idempotence check, no first-touch scan");
        }

        TCoverage = suite.Plan.Time.GetElapsedTime(runBegan);
        if (ui.WantsCoverage)
        {
            // Named tests only: the sentinel is code run outside any test, which routes a mutant but is no test.
            var reached = WarmCovered.Select(m => m.Id).ToHashSet();
            ui.CoverageKnown(
                Warm.Where(m => !reached.Contains(m.Id)).Select(m => m.Id).ToList(),
                catalog.Where(m => coverage.Map.ContainsKey(m.Id)).ToDictionary(
                    m => m.Id,
                    m => coverage.Map[m.Id].Count(t => t != CoverageMap.Sentinel)));
        }
    }

    /// <summary>Before the sweep: an earlier suite killed these, so this one doesn't run them (ADR 0002).</summary>
    public void DropKilled(IReadOnlySet<int> killed)
    {
        suite.PassOver(killed);
        if (killed.Count == 0)
        {
            return;
        }

        WarmCovered.RemoveAll(m => killed.Contains(m.Id));
        Cold.RemoveAll(m => killed.Contains(m.Id));
        WarmFirst.RemoveAll(m => killed.Contains(m.Id));
        OffFlow.RemoveAll(m => killed.Contains(m.Id));
    }

    /// <summary>Computes the first-touch scan for an overlapped second pass without mutating live routes or printing,
    /// safe to call from a background continuation while the warm sweep is still running. Cached so the later
    /// <see cref="ApplyRecheck"/> uses the same scan.</summary>
    public ResolvedRecheck ResolveRecheck(RecheckOutcome outcome)
    {
        lock (recheckLock)
        {
            if (resolvedRecheck is { } existing)
            {
                return existing;
            }
            var view = new BaselineOutcomeView(Baseline.Passed, outcome.Recheck, outcome.RecheckFile,
                Baseline.RememberedRecheck,
                RecheckLeak.Read(Baseline.Passed, outcome.Recheck, outcome.RecheckFile, Baseline.CovFile),
                Baseline.RecheckScope);
            RecheckLeak.Discard(outcome.RecheckFile);
            var warmCopy = preFirstTouchWarm.ToList();
            var coldCopy = preFirstTouchCold.ToList();
            var scan = new FirstTouchScan(view, Data.Map, warmCopy, coldCopy, suite.Plan.Workers,
                ColdBudget.EstimatedRunMs, history.RememberedFirstTouch, history.MarkedFirstTouch);
            var rerouted = scan.Plan();
            return resolvedRecheck = new ResolvedRecheck(outcome, view, scan, rerouted);
        }
    }

    /// <summary>Applies a completed overlapped second pass to this suite's baseline, routes, history and UI once the
    /// warm lanes have stopped (or before they start).</summary>
    public ResolvedRecheck ApplyRecheck(RecheckOutcome outcome, RunUi ui, bool aborted = false)
    {
        var resolved = ResolveRecheck(outcome);
        Baseline = Baseline with
        {
            Recheck = outcome.Recheck,
            RecheckFile = outcome.RecheckFile,
            WorkerPeakBytes = Math.Max(Baseline.WorkerPeakBytes, outcome.PeakBytes),
            PendingRecheck = null,
        };
        ui.RecheckFinished();
        if (outcome.LateWrites is { } lateWrites)
        {
            suite.Pool.Folder.Writes ??= lateWrites;
            if (suite.FolderWritesLine() is { } writesLine)
            {
                ui.Note(writesLine);
            }
        }
        RecheckView = resolved.View;
        FirstTouchScan.ReportIdempotence(ui, RecheckView);
        resolved.Scan.Report(ui);
        Routes.FirstTouch = resolved.Scan;
        foreach (var m in resolved.ReroutedCold)
        {
            Routes.RouteOf[m.Id] = HistoryRoute.Cold;
            Routes.TypeInitFirst.Remove(m.Id);
        }
        history.Routed(Routes);
        // A pass cut short by Ctrl-C was aborted by the user, not lost to a hang or crash: don't flag it unanswered
        // or reset the build's clean streak in history.
        RecheckUnanswered = !((aborted || outcome.Aborted) && outcome.Recheck is null)
            && IsRecheckUnanswered(Baseline, suite.Plan, FirstTouch);
        if (RecheckUnanswered)
        {
            ui.Note(
                "  ! --recheck: the second unmutated pass did not complete — no idempotence check, no first-touch scan");
        }
        return resolved;
    }

    /// <summary>Stops an overlapped recheck worker if the run exits before sweeping.</summary>
    public void CancelPendingRecheck() => Baseline?.PendingRecheck?.Cancel();

    private BaselineOutcome ApplyPendingBeforeRoute(RecheckOutcome outcome, RunUi ui)
    {
        Baseline = Baseline with
        {
            Recheck = outcome.Recheck,
            RecheckFile = outcome.RecheckFile,
            WorkerPeakBytes = Math.Max(Baseline.WorkerPeakBytes, outcome.PeakBytes),
            PendingRecheck = null,
        };
        ui.RecheckFinished();
        if (outcome.LateWrites is { } lateWrites)
        {
            suite.Pool.Folder.Writes ??= lateWrites;
        }
        RecheckView = new BaselineOutcomeView(Baseline.Passed, outcome.Recheck, outcome.RecheckFile,
            Baseline.RememberedRecheck,
            RecheckLeak.Read(Baseline.Passed, outcome.Recheck, outcome.RecheckFile, Baseline.CovFile),
            Baseline.RecheckScope);
        RecheckLeak.Discard(outcome.RecheckFile);
        FirstTouchScan.ReportIdempotence(ui, RecheckView);
        return Baseline;
    }

    private static bool IsRecheckUnanswered(BaselineOutcome baseline, RunPlan plan, FirstTouchScan firstTouch) =>
        ((plan.Recheck != RecheckMode.Off && !baseline.RecheckSkipped) || baseline.Quirks.Any(
            q => q.Outcome != QuirkOutcome.Applied))
        // No test reaches the run's mutants, so there was nothing to run twice.
        && baseline.RecheckScope is not { Tests.Count: 0 }
        && !firstTouch.Ran;
}
