using System.Diagnostics;
using Mutato.Cli.Build;
using Mutato.Cli.Coverage;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Records;
using Mutato.Cli.Scope;
using Mutato.Cli.Setup;
using Mutato.Cli.Sweep;
using Mutato.Cli.Tracing;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Run;

// The mutate pipeline. Resolve the target/test pair (flags, config, or discovery), build
// the target through csc-mutato (a type-aware Roslyn schemata rewrite emitting valid IL +
// a mutant catalog), then run its tests once per mutant in a pool of warm, coverage-
// filtered, in-process hosts — with a cold subprocess for static-ctor mutants and
// crash-respawn for hard failures — and report the score.
//
// RunAsync is the spine and reads as that phase list; each phase is a method below (the
// warm sweep, whose state would otherwise be a closure web, is the WarmSweep class),
// exchanging small records rather than shared locals. A phase that fails returns null
// after printing its own actionable error; the spine just maps that to exit code 1.
internal static partial class Orchestrator
{
    /// <param name="onBaseline">Under --baseline-only, handed each suite's baseline once its pass is reported
    /// (`mutato doctor --run`).</param>
    internal static async Task<int> RunAsync(MutateOptions opts, TimeProvider time,
        Action<BaselineDigest>? onBaseline = null)
    {
        // Nothing listens unless the environment asks, and then every span below is free.
        using var listener = RunTraceListener.FromEnvironment();
        // An interactive run keeps its setup lines for the cards; whatever no card claimed (a plan that didn't
        // resolve, a build that failed) is printed as the plain lines it was on the way out.
        try
        {
            if (RunPlan.Resolve(opts, time) is not { } plan)
            {
                return 1;
            }

            using var run = RunTrace.Run(plan.Host, plan.Workers, plan.ColdSlots, plan.TimeoutSec, plan.Filter);
            // The window (docs/run-gui) follows the run from here: it observes, and decides nothing.
            await using var gui = GuiSession.Start(
                opts.Gui,
                opts.GuiFeed,
                GuiTitle(plan),
                plan.Workers,
                plan.ColdSlots,
                plan.Time);
            int exitCode;
            try
            {
                exitCode = await RunPlanAsync(plan, run, onBaseline);
            }
            catch (ExitException stop)
            {
                run?.SetTag("exit_code", stop.ExitCode);
                // The terminal hears the reason from CliApp; the window would otherwise end without one.
                gui?.Note(stop.Message, warn: true);
                gui?.End(stop.ExitCode);
                throw;
            }
            run?.SetTag("exit_code", exitCode);
            gui?.End(exitCode);
            return exitCode;
        }
        finally
        {
            SetupLog.FlushUnclaimed();
            // Every temp file the run made, on every way out; its workers have all been disposed by now.
            RunTemp.End();
        }
    }

    /// <summary>The window's title: the targets, and the suites run against them.</summary>
    private static string GuiTitle(RunPlan plan)
    {
        var targets = SuiteBuild.DisplayName(plan.Projects.Select(Path.GetFileNameWithoutExtension).ToList()!);
        var suites = plan.TestsProjects is { Count: > 0 } several
            ? several.Select(Path.GetFileNameWithoutExtension).ToList()
            : [Path.GetFileNameWithoutExtension(plan.TestsProject ?? plan.Tests ?? "")];
        return suites is [""] ? targets : $"{targets} ← {SuiteBuild.DisplayName(suites!)}";
    }

    private static async Task<int> RunPlanAsync(RunPlan plan, Activity? run, Action<BaselineDigest>? onBaseline)
    {
        // --since with an empty diff is a PASS, not an error (a docs-only PR in CI must go
        // green) — say why and exit 0 before building anything. --baseline-only still runs:
        // its point is the suite green-check, not the mutants. A run with selectors builds anyway: only the build says
        // what the code declares, and a selector that names nothing must stop the run, not pass with it.
        if (plan.SinceScope is { IsEmpty: true } && !plan.BaselineOnly && plan.Filter is null && plan.Files is null)
        {
            return RunScope.SinceNothingToMutate(plan, "no .cs or .fs changes");
        }

        // Ctrl-C = graceful abort from here on: stop scheduling, finish in-flight work,
        // report the partial results (exit 130). A second Ctrl-C kills outright.
        using var abort = new AbortSignal(CursorGuard.RestoreNow);
        // A detached run cancelled before this process could hear the interrupt (it started after the signal) reads the
        // request here, and stops before building anything.
        if (RunReporter.Current is { CancelRequested: true })
        {
            SetupLog.Refuse("aborted (cancelled) — nothing was mutated or scored.");
            return 130;
        }
        RunReporter.Current?.Enter(RunPhase.Build);
        var gui = GuiSession.Current;
        using var abortButton = gui?.OnAbort(() => abort.RequestAbort("Abort button"));
        gui?.Phase("build", "start");

        var runBegan = plan.Time.GetTimestamp();

        // 1. Build + instrument. A Ctrl-C during the build stops the child two different ways and
        // neither comes back here: plain mode delivers a SIGINT to the whole process group, so the
        // child build dies with it, while under the live build region the terminal is raw and there
        // is no SIGINT at all — BuildProgress catches the key and kills the child itself. A SIGINT sent to
        // this process alone kills the child through BuildTooling.Abort. All exit 130 from inside
        // BuildTooling. SuiteBuilds covers the remaining case: the build survived to completion anyway.
        var buildPhase = RunTrace.Phase(run, "build");
        if (RunTrace.Build is { } timeline)
        {
            timeline.Parent = buildPhase;
        }
        if (SuiteBuilds.Run(plan, abort, buildPhase, out var buildStop) is not { } built)
        {
            return buildStop;
        }
        (plan, var suitePlans, var builds) = (built.Plan, built.SuitePlans, built.Builds);
        var (keyCatalog, targets, suiteBases, recovery) = built.Build;
        var displayName = SuiteBuild.DisplayName(targets.Select(t => t.TargetFileName).ToList());
        // The run history keys mutants from the whole build (keyCatalog): --since drops mutants by line, and a key's
        // ordinal counts identical mutants in the same member, so a scoped catalog would renumber them.
        var catalog = RunScope.Narrow(plan, keyCatalog, builds, out var scopeStop, out var disabled);
        if (scopeStop is { } nothingToMutate)
        {
            return nothingToMutate;
        }
        // The second unmutated pass's memory keys on every file beside a suite's tests, so it is read before
        // precompiling rewrites them: a run with precompiling on or off, or with a newer crossgen2, is the same build.
        var builtFingerprints = builds.Select(b =>
                plan.HistoryPaths is not null && !plan.BaselineOnly && plan.Recheck != RecheckMode.Off
                    ? RecheckMemory.BuildFingerprint(Path.GetDirectoryName(b.Tests)!)
                    : null)
            .ToArray();

        var names = suitePlans.Count == 1
            ? [Path.GetFileNameWithoutExtension(builds[0].Tests)]
            : Suite.Names(suitePlans.Select(p => p.TestsProject!).ToList());
        // Each suite tests the targets it reaches (ADR 0002), by their place in the run's order.
        var suites = suitePlans.Select((p, k) => new SuiteRun(new Suite(p, builds[k].Tests, suiteBases[k], targets,
            Enumerable.Range(0, targets.Count).Where(i => p.SuiteTargets is not { } reached
                || reached.Contains(targets[i].Project, PathCanon.Comparer)).ToList(),
            names[k], k, suitePlans.Count)
        { BuiltFingerprint = builtFingerprints[k] })).ToList();
        try
        {
            // A reason precompiling is off (a runtime that isn't installed) is usually every suite's: it is said once.
            var precompileOffSaid = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in suites)
            {
                // A suite the selection leaves nothing in takes no part, so its host can't refuse the run; it is said
                // skipped once the run's UI is up.
                if (s.Suite.Unselected() is not null)
                {
                    continue;
                }
                var mine = s.Suite.Mine(catalog);
                if (!await s.Suite.SettleHostAsync(mine, abort.Token,
                        built.Droppable ? built.Hosts[s.Suite.Index] : null))
                {
                    return 1;
                }
                if (s.Suite.Plan.Precompile)
                {
                    var work = new PrecompileWork(mine.Count, mine.Count(m => m.RunsOncePerProcess), plan.BaselineOnly);
                    var (installed, pending) = Precompile.PrepareSuite(run, s.Suite.Tests, s.Suite.Plan.TestsProject,
                        s.Suite.EffHost, work, precompileOffSaid, plan.Time);
                    s.Suite.Precompiled = installed;
                    s.Suite.PendingPrecompile = pending;
                }
            }
            if (abort.Aborted)
            {
                SetupLog.Refuse($"aborted ({abort.Why}) — nothing was mutated or scored.");
                return 130;
            }
            var tBuild = plan.Time.GetElapsedTime(runBegan);
            gui?.Phase("build", "done", RunCards.Seconds(tBuild.TotalSeconds));
            return await ScoreAsync(plan, run, abort, runBegan, suites, catalog, disabled, keyCatalog, targets, displayName,
                recovery, tBuild, onBaseline);
        }
        finally
        {
            foreach (var s in suites)
            {
                s.Dispose();
            }
        }
    }

    /// <summary>Everything after the build: each suite's coverage pass, then each suite's sweep, then the report and
    /// the run history (ADR 0002).</summary>
    private static async Task<int> ScoreAsync(RunPlan plan, Activity? run, AbortSignal abort, long runBegan,
        IReadOnlyList<SuiteRun> suites, IReadOnlyList<Mutant> catalog, IReadOnlyList<Mutant> disabled,
        IReadOnlyList<Mutant> keyCatalog,
        IReadOnlyList<BuiltTarget> targets, string displayName, InstrumentationRecovery? recovery, TimeSpan tBuild,
        Action<BaselineDigest>? onBaseline)
    {
        var several = suites.Count > 1;
        // Presentation boundary: plain lines when piped/--plain, an inline live
        // dashboard on an interactive terminal. Build/instrument output above stayed
        // plain on purpose — it scrolls; the live region spans baseline → sweep.
        await using var ui = RunUi.Create(plan.Plain, plan.Time);
        ui.AbortRequested = abort.RequestAbort;
        abort.Token.Register(
            () => ui.Note($"  aborting ({abort.Why}) — finishing in-flight mutants; press again to kill"));
        var scopeLabel = plan.ScopeLabel();
        // Type-initialization code runs once per process, so it is scored cold (SuiteRun.Route).
        var coldCount = catalog.Count(m => m.RunsOncePerProcess);
        ui.CatalogReady(displayName, catalog.Count, catalog.Count(m => m.Source is not null),
            scopeLabel, catalog.Count - coldCount, coldCount, plan.Workers);
        ui.Catalog(catalog);

        foreach (var s in suites)
        {
            s.Suite.TakeSnapshots();
        }
        foreach (var s in suites)
        {
            // A suite the selection leaves nothing in takes no part (ADR 0002), so its cold runner needn't honour it.
            if (s.Suite.SkipIfUnselected(ui))
            {
                continue;
            }
            if (s.Suite.SelectionProblem() is { } coldProblem)
            {
                SetupLog.Refuse(coldProblem);
                return 1;
            }
        }
        // A pattern no suite has a class for selects or leaves out nothing, which a misspelled one (or a test's id given
        // as its class) would otherwise do without a word.
        // An assembly that can't be read has no classes to go by, rather than none that match.
        if (suites[0].Suite.Plan.Selection is { } selection
            && suites.SelectMany(s => Suite.Classes(s.Suite.Tests)).ToList() is { Count: > 0 } classes
            && selection.Unmatched(classes) is { Count: > 0 } unmatched)
        {
            foreach (var pattern in unmatched)
            {
                ui.Note($"  ! {pattern} matches no test class{(pattern.StartsWith("--exclude", StringComparison.Ordinal) ? ", so it leaves nothing out" : "")}: "
                    + "a pattern is a class's full name or, with no dot, its bare name, * for any run of characters");
            }
        }
        foreach (var s in suites.Where(s => s.Suite.Skipped is null))
        {
            s.Suite.OpenPool(run, ui);
        }

        // The run history, read before the baseline: the second unmutated pass can take its answer from it.
        // One file per target (ADR 0002). Each target's mutants are keyed against its own directory, as a run of that
        // target alone keys them, and a run with several reads the files as one in which each mutant's entry is its own
        // target's: another target's file can hold the same key (a linked file, from another branch's catalog), and
        // that entry isn't this mutant's. A key two targets' current mutants share can't say whose verdict it holds,
        // so those mutants take no part in the history this run.
        var historyFiles = plan.HistoryPaths is { } readPaths && !plan.BaselineOnly
            ? readPaths.Select(path => HistoryReuse.Read(path, ui)).ToList()
            : null;
        var historyKeys = historyFiles is not null ? HistoryReuse.KeysByTarget(keyCatalog, targets) : null;
        var historyFile = historyFiles is not null
            ? RunHistory.Union(
                historyFiles,
                historyKeys!.ToDictionary(kv => kv.Value, kv => BuiltTarget.IndexOf(targets, kv.Key)))
            : null;
        foreach (var s in suites)
        {
            s.History.Prepare(historyFile);
        }

        // 2. Coverage, suite by suite: every suite's baseline must be green before any mutant runs (ADR 0002), and each
        // routes its mutants from its own pass. --baseline-only stops once every suite has had its pass.
        var scored = new List<SuiteRun>();
        foreach (var s in suites)
        {
            if (s.Suite.Skipped is not null)
            {
                continue;
            }
            var coverStart = plan.Time.GetElapsedTime(runBegan);
            if (several)
            {
                ui.SuiteCovering(s.Name, s.Suite.Index, suites.Count);
            }
            // Any cold-cache compilation overlaps the coverage pass in the background (compiling into the cache only,
            // so the tests' output folder stays untouched) and installs before routing and the sweep. An early exit
            // (red baseline, abort, skipped suite) cancels and drains it on dispose.
            await using var precompile = Precompile.StartBackground(s.Suite.PendingPrecompile, run, plan.Time,
                abort.Token);
            if (await s.Coverage.CoverAsync(ui, run, abort, s.Suite.Mine(catalog)) is { } stopped)
            {
                return stopped;
            }
            if (s.Suite.Skipped is not null)
            {
                // Its pass ran, so it took coverage time all the same: a selection that left it nothing to run.
                s.CoverWall = plan.Time.GetElapsedTime(runBegan) - coverStart;
                continue;
            }
            if (!plan.BaselineOnly)
            {
                if (precompile is not null)
                {
                    s.Suite.Precompiled += await precompile.FinishAndInstallAsync(ui, abort.Token);
                    if (abort.Aborted)
                    {
                        await ui.StopAsync();
                        SetupLog.Refuse($"aborted ({abort.Why}) after the baseline — no mutants were scored.");
                        return 130;
                    }
                }
                // Over the mutants of the targets it reaches (ADR 0002).
                s.Coverage.Route(ui, s.Suite.Mine(catalog), historyFile, historyKeys, runBegan);
            }
            s.CoverWall = plan.Time.GetElapsedTime(runBegan) - coverStart;
            scored.Add(s);
        }
        if (scored.Count == 0)
        {
            // The selection left every suite nothing to run: refused as one suite's empty baseline is.
            return await SuiteCoverage.RefuseEmptyBaselineAsync(suites[^1].Suite, ui, abort);
        }
        // A green baseline that reached no mutant in any target must not score: every mutant would be NoCoverage,
        // 0.0%, exit 0, which reads as "these tests test nothing" when the run simply never saw them run. Refused as an
        // empty baseline is, --baseline-only too: a real run of it would not be trustworthy. Not in a run scoped by
        // --filter, --files or --since, which instruments only that scope: there, untested code is the likelier reading
        // (a change no test reaches), and its NoCoverage is the answer the run was asked for.
        if (catalog.Count > 0 && !plan.ScopesMutants
            && scored.All(s => s.Coverage.Baseline.Failed == 0 && s.Coverage.ReachedNothing))
        {
            await SuiteCoverage.RefuseReachedNothingAsync(
                ui,
                targets,
                scored.Select(s => (s.Suite, s.Coverage)).ToList());
            // The suites did run: `mutato doctor --run` still times them, and the exit says the run can't be trusted.
            if (plan.BaselineOnly)
            {
                foreach (var s in scored)
                {
                    onBaseline?.Invoke(s.Coverage.Digest());
                }
            }
            return ExitCodes.NoResult;
        }
        if (plan.BaselineOnly)
        {
            await ui.StopAsync();
            var code = ExitCodes.Completed;
            foreach (var s in scored)
            {
                s.Coverage.ReportBaselineOnly();
                // 1, not 2: a red baseline is "no trustworthy result", and 2 means only "below break".
                code = Math.Max(code, s.Coverage.Baseline.Failed == 0 ? ExitCodes.Completed : ExitCodes.NoResult);
                onBaseline?.Invoke(s.Coverage.Digest());
            }
            return code;
        }
        // Every coverage pass, a skipped suite's included.
        var tCoverage = several ? tBuild + Sum(suites.Select(s => s.CoverWall)) : scored[0].Coverage.TCoverage;

        // How the run decides a mutant, for a survivor's history entry: every suite that would run it, as one.
        SuiteDecision SurvivorDecision(Mutant m) =>
            RunHistory.Decided(
                scored.Where(s => s.Coverage.Runs.Contains(m.Id)).Select(s => s.History.DecisionOf(m)).ToList());

        // 3–4. Sweeps, suite by suite in the run's order, each with the full lanes and its own memory: a mutant an
        // earlier suite killed is not run again.
        var killed = new HashSet<int>();
        for (var k = 0; k < scored.Count; k++)
        {
            var s = scored[k];
            if (k > 0 && abort.Aborted)
            {
                break;
            }
            if (several)
            {
                ui.SuiteSweeping(s.Name, s.Suite.Index, suites.Count);
            }
            s.Coverage.DropKilled(killed);
            await s.StartSweep().RunAsync(ui, run, abort, runBegan, SurvivorDecision);
            killed.UnionWith(s.Suite.Kills(catalog));
        }
        // The run's time ends where the last suite's sweep did, before its UI closes; a run stopped short of that
        // suite ends here.
        var tTotal = scored[^1].Sweep?.SweepEnd ?? plan.Time.GetElapsedTime(runBegan);
        var swept = scored.Where(s => s.Sweep is not null).ToList();
        var first = scored[0];
        var (tWarm, tAudit) = several
            ? (tCoverage + Sum(swept.Select(s => s.Sweep!.TWarm - s.Sweep.SweepStart)), Sum(
                swept.Select(s => s.Sweep!.TAudit)))
            : (first.Sweep!.TWarm, first.Sweep.TAudit);

        // 5. Report. An aborted run still reports (and writes the HTML/JSON for) whatever
        // was scored before the Ctrl-C — partial results beat no results.
        using var reportPhase = RunTrace.Phase(run, "report");
        var outcome = (several
            ? SuiteVerdicts.MergeRun(scored.Select(s => s.Tally()).ToList(), catalog)
            : first.Outcome(catalog)) with
        { Disabled = disabled };
        var sweeps = swept.Select(s => s.Sweep!).ToList();
        var stats = sweeps.Select(s => s.Warm.Stats()).Aggregate(SweepStats.Plus);
        var coldOutcome = ColdPhaseOutcome.Combine(sweeps.Select(s => s.ColdOutcome).ToList());
        var coldRuns = SuiteReports.ColdRuns(swept);
        SuiteReports.Tag(run, outcome, stats, coldOutcome, coldRuns, sweeps, abort.Aborted,
            several ? scored.Count : null);
        var observed = RunObservations.Observe(ui, run, swept, catalog, outcome, several);
        var exitCode = SuiteReports.Write(ui, outcome, plan, suites, scored, catalog, keyCatalog, targets, stats,
            coldOutcome, coldRuns, displayName, new PhaseTimes(tBuild, tCoverage, tWarm, tTotal, tAudit),
            abort.Aborted, recovery, observed.Reuse);
        RunObservations.Save(ui, observed, plan, targets, catalog, scored, stats.Runs.SystemicHardKills);
        return exitCode;
    }

    private static TimeSpan Sum(IEnumerable<TimeSpan> spans) =>
        spans.Aggregate(TimeSpan.Zero, (a, b) => a + b);
}
