using System.Diagnostics;
using Mutato.Cli.Build;
using Mutato.Cli.Commands;
using Mutato.Cli.Coverage;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Records;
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
    internal static async Task<int> RunAsync(MutateOptions opts, Action<BaselineDigest>? onBaseline = null)
    {
        // Nothing listens unless the environment asks, and then every span below is free.
        using var listener = RunTraceListener.FromEnvironment();
        // An interactive run keeps its setup lines for the cards; whatever no card claimed (a plan that didn't
        // resolve, a build that failed) is printed as the plain lines it was on the way out.
        try
        {
            if (RunPlan.Resolve(opts) is not { } plan)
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
                plan.ColdSlots);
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
        // its point is the suite green-check, not the mutants.
        if (plan.SinceScope is { IsEmpty: true } && !plan.BaselineOnly)
        {
            return SinceNothingToMutate(plan, "no .cs changes");
        }

        // Ctrl-C = graceful abort from here on: stop scheduling, finish in-flight work,
        // report the partial results (exit 130). A second Ctrl-C kills outright.
        using var abort = new AbortSignal();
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

        var sw = Stopwatch.StartNew();

        // 1. Build + instrument. A Ctrl-C during the build stops the child two different ways and
        // neither comes back here: plain mode delivers a SIGINT to the whole process group, so the
        // child build dies with it, while under the live build region the terminal is raw and there
        // is no SIGINT at all — BuildProgress catches the key and kills the child itself. Both exit
        // 130 from inside BuildTooling. This check covers the remaining case: the build survived to
        // completion anyway.
        var buildPhase = RunTrace.Phase(run, "build");
        if (RunTrace.Build is { } timeline)
        {
            timeline.Parent = buildPhase;
        }

        // One plan per suite, in the run's order (ADR 0002); a run's only suite runs the run's own. Each builds in turn
        // through the wrapper, instrumenting the targets it reaches: a target compiles once, in the first suite that
        // reaches it, and a later one finds it up to date.
        var suitePlans = plan.SuitePlans();
        // A run of several suites discovery found leaves out one that doesn't build or that no host can run, and scores
        // the rest: each suite's host is settled right after its build, so one left out never reaches the join.
        // A suite the user named stops the run.
        var droppable = plan.SuitesFound && suitePlans.Count > 1;
        var builds = new List<BuildOutput>();
        var hosts = new List<string?>();
        var left = new SortedDictionary<int, string>();
        // Where each suite that built put its tests, those left out by their host gate too: their builds ran.
        var builtDirs = new Dictionary<int, string>();
        plan.Bt.FailSoft = droppable;
        try
        {
            for (var k = 0; k < suitePlans.Count; k++)
            {
                // A Ctrl-C a finished build survived starts no further one.
                if (k > 0 && abort.Aborted)
                {
                    buildPhase?.Stop();
                    SetupLog.Refuse($"aborted ({abort.Why}) — nothing was mutated or scored.");
                    return 130;
                }
                BuildOutput? built;
                try
                {
                    built = SuiteBuild.Run(suitePlans[k], k);
                }
                catch (BuildTooling.BuildFailedException failed)
                {
                    left[k] = $"its build failed — {failed.FirstError}"
                        + (failed.Log.Length > 0 ? $" (full log: {failed.Log})" : "");
                    continue;
                }
                // A refusal before or after the build (a framework-only suite, a target it can't name) stops the run, found
                // suite or not: only a failed build and a host gate leave one out.
                if (built is null)
                {
                    buildPhase?.Stop();
                    gui?.Phase("build", "failed");
                    return 1;
                }
                builtDirs[k] = PathCanon.Full(Path.GetDirectoryName(built.Tests)!);
                string? host = null;
                if (droppable)
                {
                    (host, var why) = SettleFoundHost(suitePlans[k], built.Tests, suitePlans.Count);
                    if (why is not null)
                    {
                        left[k] = why;
                        continue;
                    }
                }
                builds.Add(built);
                hosts.Add(host);
            }
        }
        finally
        {
            plan.Bt.FailSoft = false;
        }
        if (left.Count > 0)
        {
            foreach (var (k, why) in left)
            {
                SetupLog.Line($"  ! {Path.GetFileName(plan.TestsProjects![k])} left out: {why}. Discovery found it; a "
                    + "suite named with --test-project stops the run instead");
            }
            if (LeftOutOverlap(plan.TestsProjects!, builtDirs, left.Keys.ToHashSet()) is { } overlap)
            {
                buildPhase?.Stop();
                SetupLog.Refuse(overlap);
                gui?.Phase("build", "failed");
                return 1;
            }
            if (RunPlan.Remaining(plan.Projects, plan.TestsProjects!, plan.Reaches!, left.Keys.ToHashSet(), plan.TargetsFound,
                    out var problem) is not { } kept)
            {
                buildPhase?.Stop();
                SetupLog.Refuse(problem!);
                gui?.Phase("build", "failed");
                return 1;
            }
            if (kept.Targets.Count < plan.Projects.Count)
            {
                var gone = plan.Projects.Where((_, i) => !kept.Targets.Contains(i)).Select(Path.GetFileName).ToList();
                SetupLog.Line($"  ! {string.Join(", ", gone)} left out with {(left.Count == 1 ? "it" : "them")}: no other "
                    + $"suite reaches {(gone.Count == 1 ? "it" : "them")}");
            }
            plan = plan.Keeping(kept);
            suitePlans = plan.SuitePlans();
        }
        if (SuitesBuildProblem(suitePlans, builds) is { } mismatch)
        {
            buildPhase?.Stop();
            gui?.Phase("build", "failed");
            SetupLog.Refuse(mismatch);
            return 1;
        }
        if (RunBuild.Join(plan.Projects, builds) is not { } build)
        {
            buildPhase?.Stop();
            gui?.Phase("build", "failed");
            return 1;
        }

        buildPhase?.SetTag("mutants", build.Catalog.Count);
        buildPhase?.SetTag("reused", RunTrace.Build is { AnyInstrumented: false });
        buildPhase?.Stop();
        if (abort.Aborted)
        {
            SetupLog.Refuse($"aborted ({abort.Why}) — nothing was mutated or scored.");
            return 130;
        }
        var (catalog, targets, suiteBases, recovery) = build;
        var displayName = SuiteBuild.DisplayName(targets.Select(t => t.TargetFileName).ToList());
        // The run history keys mutants from the whole build: --since below drops mutants by line, and a key's
        // ordinal counts identical mutants in the same member, so a scoped catalog would renumber them.
        var keyCatalog = catalog;

        // --since line filter: csc-mutato already skipped unchanged FILES (via
        // MUTATO_SINCE_FILES; fsc-mutato doesn't read it and instruments the whole
        // project — this filter is what keeps --since CORRECT there, at the cost of
        // wasted instrumentation). Drop mutants whose span misses the changed LINE
        // ranges. Before the warm/cold partition and coverage, so every downstream
        // phase — reroutes, sweep, report — sees only in-scope mutants.
        if (plan.SinceScope is { } sinceScope)
        {
            var total = catalog.Count;
            catalog = catalog.Where(m => m.Source is null
                || sinceScope.IntersectsChangedLines(m.Source.File, m.Source.StartLine, m.Source.EndLine)).ToList();
            SetupLog.Fact(SetupFact.Scope,
                $"  --since {plan.Since}: {catalog.Count} of {total} mutants intersect the changed lines",
                $"{catalog.Count:N0} of {total:N0} mutants intersect lines changed since {RunCards.Esc(plan.Since!)}");
            if (catalog.Count == 0 && !plan.BaselineOnly)
            {
                return SinceNothingToMutate(plan, "no mutants in the changed lines",
                    GeneratedInScope(GeneratedSkips(builds), plan.Files, sinceScope.ChangedFiles));
            }
        }
        // A build that left nothing to mutate stops here, before the baseline. --baseline-only still runs: its point is
        // the suite green-check, not the mutants.
        if (catalog.Count == 0 && !plan.BaselineOnly)
        {
            return NothingToMutate(plan,
                NothingToMutateWhy(GeneratedInScope(GeneratedSkips(builds), plan.Files, null), plan.ScopeLabel()));
        }

        // The second unmutated pass's memory keys on every file beside a suite's tests, so it is read before
        // precompiling rewrites them: a run with precompiling on or off, or with a newer crossgen2, is the same build.
        var builtFingerprints = builds.Select(b =>
                plan.HistoryPaths is not null && !plan.BaselineOnly && plan.Recheck != RecheckMode.Off
                    ? RecheckMemory.BuildFingerprint(Path.GetDirectoryName(b.Tests)!)
                    : null)
            .ToArray();
        // A reason precompiling is off (a runtime that isn't installed) is usually every suite's: it is said once.
        var precompileOffSaid = new HashSet<string>(StringComparer.Ordinal);
        for (var k = 0; k < builds.Count; k++)
        {
            if (suitePlans[k].Precompile)
            {
                Precompile.Suite(run, builds[k].Tests, suitePlans[k].TestsProject, precompileOffSaid, abort.Token);
            }
        }
        var tBuild = sw.Elapsed;
        gui?.Phase("build", "done", RunCards.Seconds(tBuild.TotalSeconds));

        var names = suitePlans.Count == 1
            ? [Path.GetFileNameWithoutExtension(builds[0].Tests)]
            : SuiteVerdicts.Names(suitePlans.Select(p => p.TestsProject!).ToList());
        // Each suite tests the targets it reaches (ADR 0002), by their place in the run's order.
        var suites = suitePlans.Select((p, k) => new SuiteRun(p, builds[k].Tests, suiteBases[k], targets,
            Enumerable.Range(0, targets.Count).Where(i => p.SuiteTargets is not { } reached
                || reached.Contains(targets[i].Project, PathCanon.Comparer)).ToList(),
            names[k], k, suitePlans.Count)
        { BuiltFingerprint = builtFingerprints[k] }).ToList();
        try
        {
            foreach (var s in suites)
            {
                // A suite the selection leaves nothing in takes no part, so its host can't refuse the run; it is said
                // skipped once the run's UI is up.
                if (s.Unselected() is not null)
                {
                    continue;
                }
                if (!await s.SettleHostAsync(s.Mine(catalog), abort.Token, droppable ? hosts[s.Index] : null))
                {
                    return 1;
                }
            }
            return await ScoreAsync(plan, run, abort, sw, suites, catalog, keyCatalog, targets, displayName, recovery,
                tBuild, onBaseline);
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
    private static async Task<int> ScoreAsync(RunPlan plan, Activity? run, AbortSignal abort, Stopwatch sw,
        IReadOnlyList<SuiteRun> suites, IReadOnlyList<Mutant> catalog, IReadOnlyList<Mutant> keyCatalog,
        IReadOnlyList<BuiltTarget> targets, string displayName, InstrumentationRecovery? recovery, TimeSpan tBuild,
        Action<BaselineDigest>? onBaseline)
    {
        var several = suites.Count > 1;
        // Presentation boundary: plain lines when piped/--plain, an inline live
        // dashboard on an interactive terminal. Build/instrument output above stayed
        // plain on purpose — it scrolls; the live region spans baseline → sweep.
        await using var ui = RunUi.Create(plan.Plain);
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
            s.TakeSnapshots();
        }
        foreach (var s in suites)
        {
            // A suite the selection leaves nothing in takes no part (ADR 0002), so its cold runner needn't honour it.
            if (s.SkipIfUnselected(ui))
            {
                continue;
            }
            if (s.SelectionProblem() is { } coldProblem)
            {
                SetupLog.Refuse(coldProblem);
                return 1;
            }
        }
        // A pattern no suite has a class for selects or leaves out nothing, which a misspelled one (or a test's id given
        // as its class) would otherwise do without a word.
        // An assembly that can't be read has no classes to go by, rather than none that match.
        if (suites[0].Plan.Selection is { } selection
            && suites.SelectMany(s => SuiteRun.Classes(s.Tests)).ToList() is { Count: > 0 } classes
            && selection.Unmatched(classes) is { Count: > 0 } unmatched)
        {
            foreach (var pattern in unmatched)
            {
                ui.Note($"  ! {pattern} matches no test class{(pattern.StartsWith("--exclude", StringComparison.Ordinal) ? ", so it leaves nothing out" : "")}: "
                    + "a pattern is a class's full name or, with no dot, its bare name, * for any run of characters");
            }
        }
        foreach (var s in suites.Where(s => s.Skipped is null))
        {
            s.OpenPool(run, ui);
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
        var historyKeys = historyFiles is not null ? KeysByTarget(keyCatalog, targets) : null;
        var historyFile = historyFiles is not null
            ? RunHistory.Union(
                historyFiles,
                historyKeys!.ToDictionary(kv => kv.Value, kv => BuiltTarget.IndexOf(targets, kv.Key)))
            : null;
        foreach (var s in suites)
        {
            s.PrepareHistory(historyFile);
        }

        // 2. Coverage, suite by suite: every suite's baseline must be green before any mutant runs (ADR 0002), and each
        // routes its mutants from its own pass. --baseline-only stops once every suite has had its pass.
        var scored = new List<SuiteRun>();
        foreach (var s in suites)
        {
            if (s.Skipped is not null)
            {
                continue;
            }
            var coverStart = sw.Elapsed;
            if (several)
            {
                ui.SuiteCovering(s.Name, s.Index, suites.Count);
            }
            if (await s.CoverAsync(ui, run, abort) is { } stopped)
            {
                return stopped;
            }
            if (s.Skipped is not null)
            {
                // Its pass ran, so it took coverage time all the same: a selection that left it nothing to run.
                s.CoverWall = sw.Elapsed - coverStart;
                continue;
            }
            if (!plan.BaselineOnly)
            {
                // Over the mutants of the targets it reaches (ADR 0002).
                s.Route(ui, s.Mine(catalog), historyFile, historyKeys, sw);
            }
            s.CoverWall = sw.Elapsed - coverStart;
            scored.Add(s);
        }
        if (scored.Count == 0)
        {
            // The selection left every suite nothing to run: refused as one suite's empty baseline is.
            return await suites[^1].RefuseEmptyBaselineAsync(ui, abort);
        }
        // A green baseline that reached no mutant in any target must not score: every mutant would be NoCoverage,
        // 0.0%, exit 0, which reads as "these tests test nothing" when the run simply never saw them run. Refused as an
        // empty baseline is, --baseline-only too: a real run of it would not be trustworthy. Not in a run scoped by
        // --filter, --files or --since, which instruments only that scope: there, untested code is the likelier reading
        // (a change no test reaches), and its NoCoverage is the answer the run was asked for.
        if (catalog.Count > 0 && plan is { Filter: null, Files: null, Since: null }
            && scored.All(s => s.Baseline.Failed == 0 && s.ReachedNothing))
        {
            var refused = await RefuseReachedNothingAsync(ui, targets, scored);
            // The suites did run: `mutato doctor --run` still times them, and the exit says the run can't be trusted.
            if (plan.BaselineOnly)
            {
                foreach (var s in scored)
                {
                    onBaseline?.Invoke(s.Digest());
                }
            }
            return refused;
        }
        if (plan.BaselineOnly)
        {
            await ui.StopAsync();
            var code = ExitCodes.Completed;
            foreach (var s in scored)
            {
                code = Math.Max(code, s.ReportBaselineOnly());
                onBaseline?.Invoke(s.Digest());
            }
            return code;
        }
        // Every coverage pass, a skipped suite's included.
        var tCoverage = several ? tBuild + Sum(suites.Select(s => s.CoverWall)) : scored[0].TCoverage;

        // How the run decides a mutant, for a survivor's history entry: every suite that would run it, as one.
        SuiteDecision SurvivorDecision(Mutant m) =>
            RunHistory.Decided(scored.Where(s => s.Runs.Contains(m.Id)).Select(s => s.DecisionOf(m)).ToList());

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
                ui.SuiteSweeping(s.Name, s.Index, suites.Count);
            }
            s.DropKilled(killed);
            await s.SweepAsync(ui, run, abort, sw, last: k == scored.Count - 1, SurvivorDecision);
            killed.UnionWith(s.Kills(catalog));
        }
        sw.Stop();
        var swept = scored.Where(s => s.Swept).ToList();
        var first = scored[0];
        var (tWarm, tAudit) = several
            ? (tCoverage + Sum(swept.Select(s => s.TWarm - s.SweepStart)), Sum(swept.Select(s => s.TAudit)))
            : (first.TWarm, first.TAudit);

        // 5. Report. An aborted run still reports (and writes the HTML/JSON for) whatever
        // was scored before the Ctrl-C — partial results beat no results.
        using var reportPhase = RunTrace.Phase(run, "report");
        var outcome = several ? MergedOutcome(scored, catalog) : first.Outcome(catalog);
        var stats = swept.Select(s => s.Sweep.Stats()).Aggregate(SweepStats.Plus);
        var coldOutcome = ColdPhaseOutcome.Combine(swept.Select(s => s.ColdOutcome).ToList());
        var coldRuns = swept.Sum(s => s.Cold.Count + s.Sweep.ColdConfirmations + s.Sweep.KillRechecksToCold
            + s.Sweep.UnreachedToCold + s.Sweep.UnreachedFreshNeverToCold + s.Sweep.UnreachedFirstFreshToCold
            + s.Sweep.FirstTouchReadToCold
            + s.Sweep.CleanReplaysToCold);
        if (run is not null)
        {
            run.SetTag("scored", outcome.Scored);
            run.SetTag("killed", outcome.Killed);
            run.SetTag("survived", outcome.Survived);
            run.SetTag("no_coverage", outcome.NoCoverage);
            run.SetTag("pending", outcome.Pending);
            run.SetTag("score", outcome.Score);
            run.SetTag("aborted", abort.Aborted);
            run.SetTag("respawns", stats.Respawns);
            run.SetTag("hard_kills", stats.CrashKilled);
            run.SetTag("coop_timeouts", stats.TimeoutKilled);
            run.SetTag("requeues", stats.Recycles.Requeued);
            run.SetTag("drift_recycles", stats.Recycles.Drift);
            run.SetTag("burst_recycles", stats.Recycles.Burst);
            run.SetTag("cold_runs", coldRuns);
            run.SetTag("lanes_max", stats.LanesMax);
            run.SetTag("cold_stalled", coldOutcome.Stalled);
            run.SetTag("cold_deadline", coldOutcome.Deadline);
            run.SetTag("cold_bail_rechecks", coldOutcome.BailRechecks);
            run.SetTag("cold_count_confirmed", coldOutcome.CountConfirmed);
            run.SetTag("known_kills", swept.Sum(s => s.Sweep.KnownKills));
            run.SetTag("known_kill_misses", swept.Sum(s => s.Sweep.KnownKillMisses));
            run.SetTag("probe_kills", swept.Sum(s => s.Sweep.ProbeKills));
            run.SetTag("probe_misses", swept.Sum(s => s.Sweep.ProbeMisses));
            run.SetTag("probe_shelved", swept.Sum(s => s.Sweep.ProbeShelved));
            run.SetTag("untrusted_killers", swept.Sum(s => s.Sweep.KnownKillersUntrusted));
            run.SetTag("unreached_rechecks", swept.Sum(s => s.Sweep.UnreachedRechecks));
            run.SetTag("unreached_killed", swept.Sum(s => s.Sweep.UnreachedOverturned));
            run.SetTag("unreached_fresh_never_cold",
                swept.Sum(s => s.Sweep.UnreachedFreshNeverToCold + s.Sweep.UnreachedFirstFreshToCold));
            run.SetTag("first_touch_reads", swept.Sum(s => s.Sweep.FirstTouchReads));
            run.SetTag("first_touch_read_killed", swept.Sum(s => s.Sweep.FirstTouchReadKills));
            if (several)
            {
                run.SetTag("suites", scored.Count);
            }
        }

        // The re-checked slice against what the history said of it: each disagreement is a reuse that would have
        // been wrong, and the history counts it as a flip, so that mutant isn't reused again.
        var reuses = swept.Select(s => s.Reuse).OfType<ReuseOutcome>().ToList();
        ReuseSummary? reuseSummary = null;
        if (reuses.Count > 0)
        {
            // A survivor reused by one suite is reused by every suite that runs it: counted once.
            var rechecked = reuses.SelectMany(r => r.Rechecked).DistinctBy(kv => kv.Key).ToList();
            var disagreed = rechecked.Count(kv => outcome.Verdicts.GetValueOrDefault(kv.Key).Status is var s
                && s != MutantStatus.Pending
                && (s == MutantStatus.Survived) != (kv.Value == HistoryVerdict.Survived));
            var reused = reuses.SelectMany(r => r.Reused).ToHashSet();
            reuseSummary = several
                ? new ReuseSummary(
                    reused.Count(id => outcome.Verdicts.GetValueOrDefault(id).Status == MutantStatus.Survived),
                    reused.Count(
                        id => outcome.Verdicts.GetValueOrDefault(id) is { Status: MutantStatus.Killed, Inferred: false }),
                    reused.Count(
                        id => outcome.Verdicts.GetValueOrDefault(id) is { Status: MutantStatus.Killed, Inferred: true }),
                    rechecked.Count,
                    disagreed)
                : new ReuseSummary(reuses[0].Survivors, reuses[0].Kills, reuses[0].Hangs, rechecked.Count, disagreed);
            if (rechecked.Count > 0)
            {
                ui.Note($"  history   : re-checked {rechecked.Count} reusable verdict(s) this run: "
                    + (disagreed == 0
                        ? "all agreed with the history"
                        : $"{disagreed} disagreed, and won't be reused again"));
            }
            run?.SetTag("reuse_rechecked", rechecked.Count);
            run?.SetTag("reuse_disagreed", disagreed);
        }

        var history = first.History;
        var historySource = history is null ? null : first.SourceFor(first.Reach[0]);
        // What each suite observed, then what the run observed: a kill is its killing suite's, a survivor every suite's
        // that ran it (ADR 0002).
        var observedBySuite = history is null
            ? null
            : swept.Select(s => HistoryReuse.ObserveVerdicts(s.History!, catalog.Where(s.Considers).ToList(), s.Outcome(
                catalog),
                s.Coverage.Names, s.RouteOf, s.CoveringOf, s.Sweep.KnownKillerMissed, s.Reuse?.Reused ?? [],
                s.FirstTouchMarkOf, s.Sweep.KillRecheckCold.Keys.ToHashSet(), SuiteRun.ColdCoveringOf,
                s.Sweep.Unread.Keys.ToHashSet(),
                // A type-init warm-first kill isn't read twice, so with the clean replay off nothing vouches for it.
                WarmSweep.CleanReplayOn
                    ? s.Sweep.UnnamedKills.Keys.ToHashSet()
                    : s.Sweep.UnnamedKills.Keys.Concat(s.TypeInitFirst).ToHashSet())).ToList();
        var (observedVerdicts, decidedBy) = observedBySuite is null
            ? (null, null)
            : several
                ? MergeObserved(swept, observedBySuite, outcome)
                : (observedBySuite[0], observedBySuite[0].ToDictionary(kv => kv.Key, _ => first));
        if (history is not null)
        {
            HistoryReuse.NoteChangedVerdicts(ui, history, observedVerdicts!, historySource!);
        }

        var exitCode = RunReport.Write(ui, outcome, new ReportContext(
            several ? plan with { Workers = scored.Max(s => s.Plan.Workers) } : first.Plan,
            several ? MergedCoverage(scored) : first.Coverage.Map,
            stats, swept.SelectMany(s => s.WarmCovered).ToList(),
            coldRuns,
            displayName,
            new PhaseTimes(tBuild, tCoverage, tWarm, sw.Elapsed, tAudit),
            Aborted: abort.Aborted, Audit: CombinedAudit(swept.Select(s => s.Audit).ToList()), FirstTouch: first.FirstTouch,
            Cold: coldOutcome, Recovery: recovery,
            Binds: scored.Select(s => s.Pool.Binds).Aggregate((a, b) => new BindRecurrence(a.Workers + b.Workers,
                b.WorstCount > a.WorstCount ? b.WorstName : a.WorstName, Math.Max(a.WorstCount, b.WorstCount))),
            AuditRecycles: swept.Select(s => s.AuditRecycles).Aggregate(default(WarmRecycles), (a, b) => a.Plus(b)),
            WarmFirst: swept.SelectMany(s => s.WarmFirst).ToList(),
            TypeInitFirst: swept.Sum(s => s.WarmFirst.Count(m => s.TypeInitFirst.Contains(m.Id))),
            OffFlow: swept.SelectMany(s => s.OffFlow).ToList(), Reuse: reuseSummary,
            Linked: scored.Select(s => s.Linked).OfType<string>().Distinct().ToList() is { Count: > 0 } linked
                ? string.Join(" ", linked)
                : null,
            RecheckSkippedS: scored.Sum(
                s => s.Baseline.RecheckSkipped && !s.FirstTouch.Ran ? s.Baseline.SuiteWallMs / 1000 : 0),
            TargetOf: targets.Count > 1 ? m => targets[BuiltTarget.IndexOf(targets, m.Id)].TargetFileName : null,
            FirstTouches: several ? scored.Select(s => s.FirstTouch).ToList() : null,
            Timings: several
                ? swept.Select(
                    s => new SuiteTiming(s.Name, s.WarmCovered, s.Ledger, s.Sweep.Stats(), s.Coverage.Map)).ToList()
                : null,
            KeyCatalog: keyCatalog,
            // Keyed as the reports' test ids are: led by the suite's name in a run with several.
            Baselines: scored.SelectMany(s => s.Coverage.CaseMs.Select(kv => (
                    Id: several ? SuiteVerdicts.Named(s.Name, kv.Key) : kv.Key, Ms: kv.Value)))
                .GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Ms),
            // Each suite's tests by name, with every test its verdicts name, reused ones included.
            Tests: new ReportTests(scored.ToDictionary(s => s.Name, s => (IReadOnlyList<ReportTest>)s.Coverage.TestsForReport(
                catalog.Where(s.Considers).Select(m => s.Ledger[m.Id].KilledBy).OfType<string>(),
                several ? s.Name : null)))));
        if (targets.Count > 1)
        {
            ReportTargets(ui, targets, outcome, scored: stats.SystemicHardKills == 0);
        }
        if (several)
        {
            ReportSuites(ui, suites, catalog);
        }
        // A run whose warm runs all stuck with no test running observed nothing, and its hard kills would
        // read as hangs a later run could reuse without running them: the history stays as it was.
        if (history is not null && stats.SystemicHardKills > 0)
        {
            ui.Report(
                "  history   : not written — every warm run was hard-killed with no test running, so this run observed no verdict");
        }
        else if (history is not null)
        {
            var bySuite = scored.Select(s => new SuiteObservation(
                HistoryReuse.ObserveRecheck(s.TestBuild, s.FirstTouch, s.RecheckUnanswered, history.Keys, s.HistoryHost,
                    s.HistorySetup),
                // A suite an aborted run never swept measured no lanes, and leaves its memory record as it was.
                s.Swept
                    ? MemoryRecord.Observe(s.HistorySetup, s.Sweep.Memory, s.MemoryRemembered,
                        s.Baseline.FirstPassPeakBytes, s.Pool.Cpu.LargestColdBytes, RunHistory.Today)
                    : null)).ToList();
            // Each target's observations into its own file, in the run's order, which is path order, so two runs never
            // wait on each other's locks in opposite orders (ADR 0002). What the run learned of each suite (the second
            // unmutated pass, the memory it measured) goes into the file of every target it reaches, under that suite's
            // setup. A target no suite that took part reaches learned nothing, and its file is left as it was.
            for (var k = 0; k < targets.Count; k++)
            {
                var reaching = Enumerable.Range(0, scored.Count).Where(i => scored[i].Reaches(k)).ToList();
                if (reaching.Count == 0)
                {
                    continue;
                }
                var lead = scored[reaching[0]];
                var owned = catalog.Where(m => BuiltTarget.IndexOf(targets, m.Id) == k).Select(m => m.Id).ToHashSet();
                var ownedObserved = observedVerdicts!.Where(kv => owned.Contains(kv.Value.Mutant.Id))
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
                HistoryReuse.Save(ui, history with { Path = plan.HistoryPaths![k] },
                    ownedObserved,
                    lead.SourceFor(k),
                    reaching.Select(i => bySuite[i]).ToList(),
                    ownedObserved.ToDictionary(kv => kv.Key, kv => decidedBy![kv.Key].FirstTouchKeyOf(kv.Value.Mutant)),
                    // A reused verdict isn't observed, but a first-touch mark this run found for it is kept all the same,
                    // on an entry the first suite that reaches it wrote.
                    catalog.Where(m => owned.Contains(m.Id) && lead.Reuse?.Reused.Contains(m.Id) == true
                            && history.Keys.ContainsKey(m.Id))
                        .Select(m => (Key: history.Keys[m.Id], Mark: lead.FirstTouchMarkOf(m)))
                        .Where(x => x.Mark is not null)
                        .ToDictionary(x => x.Key, x => x.Mark!.Value));
            }
        }
        return exitCode;
    }

    private static TimeSpan Sum(IEnumerable<TimeSpan> spans) =>
        spans.Aggregate(TimeSpan.Zero, (a, b) => a + b);

    /// <summary>Every mutant's history key, each target's keyed against its own directory (ADR 0002), less any key two
    /// targets share: a linked file at the same depth in both gives its mutants one key, and the entry under it can't
    /// say which target's verdict it is.</summary>
    internal static Dictionary<int, ulong> KeysByTarget(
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

    /// <summary>A line per target of a run with several (ADR 0002): the run's score covers them all, and these say where
    /// it comes from.</summary>
    private static void ReportTargets(RunUi ui, IReadOnlyList<BuiltTarget> targets, RunOutcome outcome,
        bool scored = true)
    {
        var width = targets.Max(t => t.TargetFileName.Length);
        for (var k = 0; k < targets.Count; k++)
        {
            var mine = outcome.Catalog.Where(m => BuiltTarget.IndexOf(targets, m.Id) == k).ToList();
            var o = RunOutcome.From(mine, outcome.Verdicts, outcome.FirstTouchLeftWarm);
            ui.Report($"  target    {targets[k].TargetFileName.PadRight(width)}  {o.Scored} mutants · {o.Killed} killed · "
                + $"{o.Survived} survived · {o.NoCoverage} no-cover"
                + (o.Unverified > 0 ? $" · {o.Unverified} unverified" : "")
                + (o.Pending > 0 ? $" · {o.Pending} pending" : "")
                // A run that gives no score gives none per target either.
                + (scored && o.Killed + o.Survived + o.NoCoverage > 0 ? $" · {o.Score:F1}%" : ""));
        }
    }

    /// <summary>How many fresh-worker starts a cold run has to cost before a known killer is tried alone.
    /// MUTATO_KNOWN_KILLER_PAYOFF overrides it, for fixtures whose whole suite runs in a second; never a real run's
    /// setting.</summary>
    private static readonly double KnownKillerPayoff =
        double.TryParse(EnvKnobs.KnownKillerPayoff.Value, System
            .Globalization
            .NumberStyles
            .Float,
            System.Globalization.CultureInfo.InvariantCulture, out var payoff) ? payoff : 12;

    /// <summary>How many fresh-worker starts a cold run has to cost before the cold probe tries it
    /// (<see cref="ColdProbePlan.PayoffStarts"/>). MUTATO_COLD_PROBE_PAYOFF overrides it, for fixtures whose whole suite
    /// runs in a second; never a real run's setting.</summary>
    private static readonly double ColdProbePayoff =
        double.TryParse(EnvKnobs.ColdProbePayoff.Value,
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
            out var payoff) ? payoff : ColdProbePlan.PayoffStarts;

    /// <summary>The cold probe (<see cref="WarmSweep.ProbeColdAsync"/>): on by default where a cold run is worth
    /// <see cref="ColdProbePayoff"/> worker starts. MUTATO_COLD_PROBE=0 turns it off, to compare against or to rule
    /// it out.</summary>
    private static readonly bool ColdProbeEnabled = EnvKnobs.ColdProbe.Value != "0";

    /// <summary>Stops a phase's span when its work finishes, not when the run next looks at it: the cold
    /// phase can be done while the isolation audit is still running.</summary>
    private static async Task<T> EndsPhase<T>(Task<T> work, Activity? phase)
    {
        try
        {
            return await work;
        }
        finally
        {
            phase?.Stop();
        }
    }

    /// <summary>Why a run can't go on without the suites at <paramref name="left"/>; null when it can. A suite left
    /// out by its host gate was built: if it built into a kept suite's output directory, its build may have replaced what
    /// that suite's tests load, as <see cref="SuitesBuildProblem"/> refuses for two kept suites. <paramref name="builtDirs"/>:
    /// each built suite's output directory, by its index in <paramref name="suites"/>.</summary>
    internal static string? LeftOutOverlap(IReadOnlyList<string> suites, IReadOnlyDictionary<int, string> builtDirs,
        IReadOnlySet<int> left)
    {
        foreach (var (k, dir) in builtDirs.Where(d => left.Contains(d.Key)).OrderBy(d => d.Key))
        {
            if (builtDirs.Where(d => !left.Contains(d.Key) && PathCanon.Comparer.Equals(d.Value, dir))
                    .Select(d => d.Key).Order().FirstOrDefault(-1) is var kept and >= 0)
            {
                return $"{Path.GetFileName(suites[k])} and {Path.GetFileName(suites[kept])} both build into {dir}: "
                    + $"the build of {Path.GetFileName(suites[k])}, left out, may have replaced what "
                    + $"{Path.GetFileName(suites[kept])}'s tests load. Give them their own output paths, or name the "
                    + "suites to run with --test-project";
            }
        }
        return null;
    }

    /// <summary>A green baseline whose coverage pass reached no mutant in any target, refused: the run stops with 1.
    /// The run can't tell an adapter that runs the tests out of process from tests that never call into the target, so
    /// the message names both.</summary>
    private static async Task<int> RefuseReachedNothingAsync(RunUi ui, IReadOnlyList<BuiltTarget> targets,
        IReadOnlyList<SuiteRun> suites)
    {
        RunReporter.Current?.Problem(RunProblem.BaselineReachedNothing);
        await ui.StopAsync();
        SetupLog.Refuse(ReachedNothingMessage(
            targets.Select(t => Path.GetFileName(t.Project)).ToList(),
            suites.Select(s => s.Name).ToList(),
            suites.Sum(s => s.Baseline.Passed)));
        return ExitCodes.NoResult;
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

    /// <summary>The host a found suite of a run of several runs on, settled right after its build, or why none
    /// can, in a few words, which leaves the suite out. Neither for a suite the selection leaves nothing in: that takes
    /// it out of the run later, as for any suite.</summary>
    private static (string? Host, string? Why) SettleFoundHost(RunPlan plan, string tests, int suites)
    {
        if (SuiteRun.UnselectedIn(plan.Selection, suites > 1, tests) is not null)
        {
            return (null, null);
        }
        var said = new StringWriter();
        if (HostGate.EvaluateDetailed(Path.GetDirectoryName(tests)!, plan.Host, said, tests).Host is { } host)
        {
            // A warning the gate gave about a suite it settled is still said.
            if (said.ToString().TrimEnd() is { Length: > 0 } warning)
            {
                Out.Warn(warning);
            }
            return (host, null);
        }
        var first = said.ToString().Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        first = first.StartsWith("unsupported: ", StringComparison.Ordinal) ? first["unsupported: ".Length..] : first;
        var dash = first.IndexOf(" — ", StringComparison.Ordinal);
        return (null, dash > 0 ? first[..dash] : first.Length > 0 ? first : "no host mutato has can run it");
    }

    /// <summary>Which refusal is asking for a second opinion — it decides how the probe's
    /// answer should be read, not how it is taken.</summary>
    private enum Refusal
    {
        /// <summary>A host gate refused to bind the suite (MTP 1.x). The question is whether the
        /// suite itself is healthy, i.e. whether the limitation is ours.</summary>
        UnbindableHost,

        /// <summary>The baseline ran zero tests. The question is whether ANY runner can see
        /// tests here, i.e. host binding versus an empty suite.</summary>
        EmptyBaseline,
    }

    /// <summary>Why the bare cold exec can't run exactly this selection, or null when it can (or the host's cold runs
    /// don't take a bare exec): a runner mutato can't spell a filter for would run every test, and TUnit's tree filter
    /// can't tell two classes of one name apart in some namespace layouts.</summary>
    private static string? ColdSelectionProblem(TestSelection? selection, string effHost, string tests, string testDir)
    {
        if (selection is null || TestHostRegistry.Info(effHost).ColdViaWorker)
        {
            return null;
        }

        if (!TestHostRegistry.ColdExecCanFilter(testDir))
        {
            return $"{selection.Describe()}: the cold runs on the {effHost} host would run every test, since mutato can't "
                + "tell this suite's runner which classes to run (it knows xUnit v3 and TUnit). Run without a test selection, or "
                + "pick another --host.";
        }

        try
        {
            _ = TestHostRegistry.ColdExecFilterArgs(testDir, selection, TestSelection.CandidateClasses(tests));
            return null;
        }
        catch (InvalidOperationException e)
        {
            return e.Message + ".";
        }
    }

    /// <summary>Ask the suite's own runner — over MTP server mode, discovery only, binding no
    /// platform type — what it can see, and print the answer under a refusal that could not
    /// otherwise tell "mutato cannot host this" from "there is nothing here to host". Strictly a
    /// diagnostic on an already-failing path: it runs no test, changes no verdict, and its own
    /// failure is just another line.</summary>
    private static async Task ReportServerModeProbeAsync(string tests, string testDir, Refusal refusal,
        CancellationToken ct, TestSelection? selection = null)
    {
        if (!ServerModeProbe.Applies(testDir))
        {
            return;
        }

        // The run's AbortSignal already owns Ctrl-C here, and it deliberately swallows the first
        // press — so without this token a probe would hold an aborting run for its whole budget.
        var result = await ServerModeProbe.RunAsync(tests, ServerModeProbe.DiagnosticTimeout, ct);
        if (ct.IsCancellationRequested)
        {
            // Cancelled by the user, not by the suite. Saying nothing is the only honest option:
            // the lines below would read a Ctrl-C as evidence about the test app. The exit code is
            // unchanged — the refusal that asked for this diagnostic is still what ended the run,
            // and relabelling it as an abort would mislead anything reading it in CI.
            return;
        }
        SetupLog.Refuse($"  server-mode probe: {ServerModeProbe.Summarize(result)}");
        SetupLog.Refuse("  " + (result, refusal) switch
            {
                ({ Connected: false }, _) =>
                    "so the probe adds nothing here — the suite could not be driven by its own runner either, "
                    + "which usually means the failure is in the test app itself rather than in how mutato hosts it.",
                ({ TestCount: 0 }, _) =>
                    "so the suite really does run no tests under its own runner — fix that first; no host can score an empty suite.",
                (_, Refusal.UnbindableHost) =>
                    "so the suite is healthy and the refusal above is mutato's in-process binding, not your tests.",
                // With a test selection in play the probe cannot narrow it further: it discovers the WHOLE
                // suite, so a non-empty count rules out "there are no tests" and leaves exactly two
                // candidates. Naming both beats picking one.
                _ when selection is not null =>
                    $"so the suite IS discoverable: either {selection.Describe()} leaves no class with tests here, "
                    + "or the host did not bind the suite (try another --host: mtp, vstest).",
                _ =>
                    "so the suite IS discoverable and the empty baseline is a host-binding problem, not an empty suite — "
                    + "try another --host (mtp, vstest).",
            });
    }

    /// <summary>--since found nothing to run: report the empty scope as a pass (exit 0).
    /// An empty Stryker JSON is still written when asked for, so CI report parsers see a
    /// well-formed artifact; the HTML report is skipped — this message is the artifact.</summary>
    private static int SinceNothingToMutate(RunPlan plan, string why, int generated = 0)
    {
        var baseSha = plan.SinceScope!.BaseSha;
        var mergeBase = baseSha[..Math.Min(12, baseSha.Length)];
        // Changed files skipped as generated are the one cause a flag undoes.
        var hint = generated > 0
            ? $"; {generated} changed file(s) were skipped as generated: pass --include-generated to mutate them"
            : "";
        Out.Say($"  --since {plan.Since}: {why} since merge-base {mergeBase} — nothing to mutate{hint}.");
        // A detached run's status says so too, or `status` reads a bare "completed".
        RunReporter.Current?.NothingToMutate($"{why} since {plan.Since}, merge-base {mergeBase}{hint}");
        return WriteEmptyReport(plan);
    }

    /// <summary>What each target's compile skipped as generated. A target an earlier suite built is read again by a
    /// later one, and a per-run sidecar only the first time, so each target's fullest record stands.</summary>
    private static List<GeneratedSkip> GeneratedSkips(IEnumerable<BuildOutput> builds) =>
        builds.SelectMany(b => b.Parts)
            .GroupBy(p => p.Project, PathCanon.Comparer)
            .Select(g => g.Select(p => p.Generated).MaxBy(s => s.Files.Count)!)
            .ToList();

    /// <summary>How many of the skipped generated files the run's scope would otherwise have mutated: those
    /// <paramref name="files"/> (--files) matches, and, under --since, those in <paramref name="changed"/>. A generated
    /// file outside the scope is no reason the scope is empty, so it earns no --include-generated hint.</summary>
    internal static int GeneratedInScope(IReadOnlyList<GeneratedSkip> skipped, string? files,
        IReadOnlyCollection<string>? changed)
    {
        var globs = FileGlob.Split(files);
        var changedSet = changed is null ? null : new HashSet<string>(changed, PathCanon.Comparer);
        return skipped.SelectMany(s => s.Files)
            .Distinct(PathCanon.Comparer)
            .Count(f => (globs.Length == 0 || globs.Any(g => FileGlob.Matches(g, f)))
                && (changedSet is null || changedSet.Contains(f)));
    }

    /// <summary>Why a build left no mutants: the generated files in scope it skipped, when there are any, since
    /// that is the one a flag undoes; otherwise the scope that held none.</summary>
    internal static string NothingToMutateWhy(int generated, string scope) =>
        generated > 0
            ? $"no mutants in {scope} after skipping {generated} generated file(s): pass --include-generated to mutate them"
            : $"no mutants in {scope}";

    /// <summary>A build that left no mutants: said, and the run ends completed with an empty report, as a --since run
    /// with nothing changed does. An empty scope passes unmeasured (<see cref="ExitCodes.IsBelowBreak"/>).</summary>
    private static int NothingToMutate(RunPlan plan, string why)
    {
        SetupLog.Urgent($"mutato: {why} — nothing to mutate, so the run stops before the baseline.");
        RunReporter.Current?.NothingToMutate(why);
        return WriteEmptyReport(plan);
    }

    private static int WriteEmptyReport(RunPlan plan)
    {
        if (plan.Json is { } jf)
        {
            if (Path.GetDirectoryName(jf) is { Length: > 0 } dir)
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(jf, ReportSchema.BuildReport(RunOutcome.Empty));
            Out.Say($"  Stryker JSON: {jf}");
        }

        return 0;
    }
}
