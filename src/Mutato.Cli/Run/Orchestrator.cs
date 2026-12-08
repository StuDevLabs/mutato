using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Channels;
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
            var exitCode = await RunPlanAsync(plan, run, onBaseline);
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
            Console.Error.WriteLine("aborted (cancelled) — nothing was mutated or scored.");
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
                    Console.Error.WriteLine($"aborted ({abort.Why}) — nothing was mutated or scored.");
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
            Console.Error.WriteLine($"aborted ({abort.Why}) — nothing was mutated or scored.");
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
                PrecompileSuite(run, builds[k].Tests, suitePlans[k].TestsProject, precompileOffSaid, abort.Token);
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
                Console.Error.WriteLine(coldProblem);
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
            ? readPaths.Select(path => ReadHistory(path, ui)).ToList()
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
            : swept.Select(s => ObserveVerdicts(s.History!, catalog.Where(s.Considers).ToList(), s.Outcome(catalog),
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
            NoteChangedVerdicts(ui, history, observedVerdicts!, historySource!);
        }

        var exitCode = Report(ui, outcome, new ReportContext(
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
                ObserveRecheck(s.TestBuild, s.FirstTouch, s.RecheckUnanswered, history.Keys, s.HistoryHost,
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
                SaveHistory(ui, history with { Path = plan.HistoryPaths![k] },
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

    /// <summary>The run history as this run reads it: the file, every mutant's key, the uids each known killer
    /// resolves to here, and the commit the run started at, which its observations are recorded against.</summary>
    private sealed record LoadedHistory(string Path, RunHistory File, Dictionary<int, ulong> Keys,
        Dictionary<int, string[]> KnownKillers, string Commit)
    {
        /// <summary>The known killers worth trying alone: not the ones that already failed to kill alone.</summary>
        public Dictionary<int, string[]> AloneKillers() => KnownKillers
            .Where(kv => !File.Entries[Keys[kv.Key]].KillerFailedAlone)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    /// <summary>Hashes every covering test's code once, so a reused verdict dies with an edit to a test and not
    /// only with a rename. Null when the test assembly can't be read.</summary>
    /// <param name="ui">Where to say what the hashing found; null to say nothing (a run with several targets hashes
    /// once per target and says it once).</param>
    private static TestCodeFingerprint? FingerprintTestCode(string tests, IReadOnlyList<string> targetFileNames,
        CoverageData coverage,
        RunUi? ui, string? testsProjectDir)
    {
        var sw = Stopwatch.StartNew();
        var diag = new StringWriter();
        var code = TestCodeFingerprint.TryOpen(tests, targetFileNames, diag, testsProjectDir);
        if (diag.ToString().TrimEnd() is { Length: > 0 } problem)
        {
            ui?.Note(problem);
        }
        if (code is null)
        {
            return null;
        }

        foreach (var name in coverage.CaseMs.Keys.Concat(coverage.Names.Uids).Distinct().Select(coverage.Names.NameOf)
            .Distinct(StringComparer.Ordinal))
        {
            code.Of(name);
        }
        ui?.Note($"  history   : test code hashed in {sw.Elapsed.TotalSeconds:F1}s — {code.ByOwnCode:N0} test(s) by their own code, "
            + $"{code.ByAllCode:N0} by all the test code (a name not tied to one method)"
            + (code.Unreadable > 0
                ? $"; {code.Unreadable:N0} method(s) couldn't be read and are compared by their raw bytes"
                : ""));
        return code;
    }

    /// <summary>The history file as it is when the run starts; empty, after saying why, when it can't be read.
    /// </summary>
    private static RunHistory ReadHistory(string path, RunUi ui)
    {
        var diag = new StringWriter();
        var file = RunHistory.Load(path, diag);
        if (diag.ToString().TrimEnd() is { Length: > 0 } problem)
        {
            ui.Note(problem);
        }
        return file;
    }

    private static LoadedHistory LoadHistory(string path, RunHistory file, Dictionary<int, ulong> keys, RunPlan plan,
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

    /// <summary>What reuse did this run: the verdicts it took from the history, and the ones whose turn it was
    /// to be re-checked instead, with what the history expected of them.</summary>
    private sealed record ReuseOutcome(HashSet<int> Reused, int Survivors, int Kills, int Hangs,
        Dictionary<int, HistoryVerdict> Rechecked);

    /// <summary>Takes from the history every verdict <see cref="RunHistory.CanReuse"/> allows, and leaves the rest to be
    /// run: those not reusable, and the slice whose <see cref="RunHistory.RecheckTurn"/> it is, which runs as usual and
    /// is compared with the history when the run ends. <paramref name="decisionOf"/> is how this run decides a mutant,
    /// for its entry to be checked against: a survivor's entry by every suite that would run it (ADR 0002).</summary>
    private static ReuseOutcome ReuseFromHistory(LoadedHistory history, List<Mutant> warmCovered, List<Mutant> cold,
        Func<Mutant, HistoryEntry, SuiteDecision> decisionOf, int timeoutSec, VerdictLedger ledger, RunUi ui)
    {
        var reused = new HashSet<int>();
        var rechecked = new Dictionary<int, HistoryVerdict>();
        int survivors = 0, kills = 0, hangs = 0, due = 0, oldest = 0;
        var today = RunHistory.Today;
        foreach (var m in warmCovered.Concat(cold))
        {
            if (!history.Keys.TryGetValue(m.Id, out var key) || !history.File.Entries.TryGetValue(key, out var e))
            {
                continue;
            }
            var d = decisionOf(m, e);
            if (!history.File.CanReuse(e, d.Covering, d.Route, d.Host, d.Suite, timeoutSec, d.Setup, d.Setups))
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
                    reason: "reused from the run history: it survived last run, and its member's code and covering tests are unchanged");
                survivors++;
            }
            else if (e.Verdict == HistoryVerdict.Killed)
            {
                // The report names the test that killed it, in the id space coveredBy uses, when that test is still here.
                var by = history.KnownKillers.TryGetValue(m.Id, out var uids) && uids.Length == 1 ? uids[0] : null;
                ledger.Record(m.Id, MutantStatus.Killed, killedBy: by,
                    reason: $"reused from the run history: a named test killed it in each of the last {e.Streak} runs, and its member's code and covering tests are unchanged");
                kills++;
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
            ui.Note($"  history   : {survivors} survivor(s), {kills} kill(s) and {hangs} hang(s) reused, not re-run: same code in "
                + $"their members and same covering tests as before; {rechecked.Count} more re-checked this run · --no-reuse re-scores them all");
        }
        if (due > 0)
        {
            ui.Note($"  history   : {due} reused verdict(s) last ran over {RunHistory.RefreshDays} days ago (oldest {oldest} days). "
                + "Reuse can't see package versions or files the tests read; a periodic run with --no-reuse refreshes them all");
        }
        return new ReuseOutcome(reused, survivors, kills, hangs, rechecked);
    }

    /// <summary>What this run's second unmutated pass tells the history, or null when it has nothing to say: no
    /// pass, no build fingerprint, or an answer taken from the history. A pass that was asked for and never answered
    /// restarts the build's clean streak, and so does a clean one whose first-touch mutants can't all be keyed, since
    /// the answer would then name too few.</summary>
    private static RecheckObservation? ObserveRecheck(ulong? build, FirstTouchScan scan, bool unanswered,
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
        return new RecheckObservation(b, VerdictEpoch.Engine, host, setup, a, firstTouch);
    }

    /// <summary>What this run observed of each mutant, for the history (see <see cref="SaveHistory"/>). A reused verdict
    /// wasn't observed, so its record carries over as it was. <paramref name="firstTouchOf"/> gives the first-touch mark
    /// of a mutant this run's pass or an earlier run's found first-touch only. A mutant in
    /// <paramref name="wentCold"/> went on from a fresh read to a cold full-suite run, so it is recorded as a cold verdict
    /// (<see cref="RunHistory.ObservedAs"/>).</summary>
    private static Dictionary<ulong, (Mutant Mutant, HistoryEntry Entry)> ObserveVerdicts(LoadedHistory history,
        IReadOnlyList<Mutant> catalog, RunOutcome outcome, TestNames names, IReadOnlyDictionary<int, HistoryRoute> routeOf,
        Func<Mutant, uint> coveringOf, IReadOnlyDictionary<int, byte> missedAlone, IReadOnlySet<int> reused,
        Func<Mutant, uint?> firstTouchOf, IReadOnlySet<int> wentCold, Func<Mutant, uint> coldCoveringOf,
        IReadOnlySet<int> unread, IReadOnlySet<int>? unnamedKills = null)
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
            var (route, covering) = RunHistory.ObservedAs(routeOf.GetValueOrDefault(m.Id), coveringOf(m),
                wentCold.Contains(m.Id), coldCoveringOf(m));
            HistoryEntry now;
            if (v.Status == MutantStatus.Timeout || (v.Status == MutantStatus.Killed && v.Inferred))
            {
                now = new HistoryEntry(HistoryVerdict.Hung, Route: route, Covering: covering,
                    HangOverrun: v.Overrun);
            }
            else if (v.Status == MutantStatus.Killed)
            {
                // A warm kill decided with the clean replay off names no test: nothing checked that the worker didn't
                // cause it, so a later run must neither reuse it nor skip its replay.
                // A first-touch read's kill rests on its file's tests, outside its covering key: it keeps no test either.
                uint? killer = v.KilledBy is { } uid && (WarmSweep.CleanReplayOn || route != HistoryRoute.Warm)
                    && unnamedKills?.Contains(m.Id) != true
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
                now = new HistoryEntry(HistoryVerdict.Survived, Route: route, Covering: covering);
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
    private static void NoteChangedVerdicts(RunUi ui, LoadedHistory history,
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
    private static void SaveHistory(RunUi ui, LoadedHistory history,
        IReadOnlyDictionary<ulong, (Mutant Mutant, HistoryEntry Entry)> observed, HistorySource source,
        IReadOnlyList<SuiteObservation> suites, IReadOnlyDictionary<ulong, uint> firstTouchKeys,
        IReadOnlyDictionary<ulong, uint> reusedMarks)
    {
        try
        {
            if (HistoryStore.Save(history.Path, observed.ToDictionary(kv => kv.Key, kv => kv.Value.Entry), source,
                    Console.Error, suites, firstTouchKeys, reusedMarks) is { } next)
            {
                // Through the UI's report tail, so an interactive run files it with the run's other notes.
                ui.Report($"  history   {next.Entries.Count} mutant(s) → {HistoryStore.Display(history.Path)}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Console.Error.WriteLine($"  ! history not written to {history.Path}: {e.Message}");
        }
    }

    /// <summary>
    /// Re-decide a deterministic slice of the warm verdicts in a second pass with a different
    /// lane composition, and report any that came out differently — see <see cref="IsolationAudit"/>
    /// for why a disagreement is proof and agreement is not.
    /// <para>
    /// The first pass stays authoritative: a divergence means neither verdict is trustworthy, and
    /// silently adopting the audit's answer would just swap one arbitrary verdict for another while
    /// making the run's output depend on whether the audit was enabled. So the audit sweep records
    /// into its own ledger — the run's ledger is never touched — and the finding is surfaced instead.
    /// </para>
    /// <para>
    /// Needs at least two lanes: with one worker there is only one process, so the second pass
    /// inherits the same frozen state and would agree with the first for the wrong reason.
    /// </para>
    /// </summary>
    /// <returns>The finding, and the audit sweep's own drift-watch counters — its workers come
    /// from the same pool as the primary sweep's, so a claim the report makes about "this run"
    /// (the bind-recurrence banner, which counts pool-wide workers) has to see them too.</returns>
    private static async Task<(IsolationAudit? Audit, WarmRecycles Recycles)> RunIsolationAuditAsync(
        WorkerPool pool, RunUi ui, CoverageData coverage,
        List<Mutant> warmCovered, RunPlan plan, double suiteWallMs, VerdictLedger ledger, CancellationToken abort,
        Activity? run, long laneCeilingBytes = 0, StrongBox<WarmSweep?>? laneSweep = null)
    {
        if (plan.AuditPercent <= 0 || warmCovered.Count == 0 || abort.IsCancellationRequested)
        {
            return (null, default);
        }

        if (plan.Workers < 2)
        {
            ui.Note("  isolation audit skipped: needs ≥2 warm lanes to vary lane composition (--workers 1)");
            return (null, default);
        }

        var sample = IsolationAudit.Sample(warmCovered, plan.AuditPercent);
        ui.Note($"  isolation audit: re-deciding {sample.Count} of {warmCovered.Count} mutants in a second pass …");

        var auditLedger = new VerdictLedger();
        var auditSweep = new WarmSweep(
            pool,
            ui,
            coverage,
            sample,
            plan.TimeoutSec,
            suiteWallMs,
            abort,
            auditLedger,
            SweepKind.Audit);
        using var phase = RunTrace.Phase(run, "audit");
        auditSweep.TracePhase = phase;
        // Its lanes share the memory with the cold runs still going, as the sweep's did.
        auditSweep.LaneCeilingBytes = laneCeilingBytes;
        if (laneSweep is not null)
        {
            laneSweep.Value = auditSweep;
        }

        await auditSweep.RunAsync(plan.Workers);
        return (IsolationAudit.Compare(sample, ledger, auditLedger), auditSweep.Stats().Recycles);
    }

    private const int ColdRecheckSlots = 4;

    /// <summary>
    /// Decides again, once the sweep is over, every kill whose failure named a snapshot file — see
    /// <see cref="SnapshotFiles"/>. Unlike the audit this records into the run's own ledger: the first
    /// reading had no claim to be right, and the second has little or nothing to collide with.
    /// <para>
    /// A cold kill can cost a whole suite, so the ones that have to run alone stop once they have taken as long as the
    /// rest of the run (with a minute's allowance for a short one), and any left keep the reading they
    /// have and are counted.
    /// </para>
    /// </summary>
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

    /// <summary>The kills taken as read whose failure turned out suspect (<see cref="SharedFailures{T}"/>), each
    /// decided again in a fresh worker, on no more lanes than the sweep ran.</summary>
    private static async Task RecheckSharedFailuresAsync(WarmSweep sweep, WorkerPool pool, RunUi ui, CoverageData coverage,
        RunPlan plan, double suiteWallMs, VerdictLedger ledger, CancellationToken abort, Activity? run)
    {
        var suspects = sweep.SharedSuspects.DistinctBy(m => m.Id).OrderBy(m => m.Id).ToList();
        if (suspects.Count == 0)
        {
            return;
        }

        if (!SharedFailureRecheck.Withdraw(suspects.Select(m => m.Id), ledger, sweep.SnapshotKills, sweep.SnapshotWithdrawn,
                abort))
        {
            return;
        }

        using var phase = RunTrace.Phase(run, "shared-failure");
        var recheck = new WarmSweep(pool, ui, coverage, suspects, plan.TimeoutSec, suiteWallMs, abort, ledger,
            SweepKind.SharedFailureRecheck)
        { TracePhase = phase };
        await recheck.RunAsync(Math.Clamp(sweep.LanesMax, 1, suspects.Count));
        // Its kills that named a snapshot file are decided again with the sweep's, after this.
        foreach (var (id, kill) in recheck.SnapshotKills)
        {
            sweep.SnapshotKills[id] = kill;
        }
        // And its timeouts are the run's, for the summary's timeout totals and hard-kill breakdown.
        sweep.TakeTimeouts(recheck);
        var survived = suspects.Count(m => ledger.StatusOf(m.Id) == MutantStatus.Survived);
        var left = suspects.Count(m => ledger.StatusOf(m.Id) == MutantStatus.Pending);
        ui.Note($"  note      : {suspects.Count - left} kill(s) taken as read before their failure turned out suspect, "
            + $"re-decided in a fresh worker; {survived} of them survived there"
            + (left > 0 ? $"; {left} not re-decided (the run stopped first), left unscored." : "."));
    }

    /// <summary>The timeout kills the scoring sweep held back as no verdict (<see cref="AloneRescore"/>),
    /// each read again on one lane now that every lane and cold run is done, which decides it. Not when every warm run
    /// of the sweep was stuck in the suite's set-up: that run gives no score, and reading each again alone would
    /// only spend another set-up allowance apiece, so the held kills are scored as they were read.</summary>
    private static async Task RescoreHeldAloneAsync(WarmSweep sweep, WorkerPool pool, RunUi ui, CoverageData coverage,
        RunPlan plan, double suiteWallMs, VerdictLedger ledger, CancellationToken abort, Activity? run)
    {
        var held = AloneRescore.MostDoubtfulFirst(sweep.HeldForAlone.Values, h => h.Spun, h => h.NoTest, h => h.Margin,
                h => h.M.Id)
            .ToList();
        if (held.Count == 0 || abort.IsCancellationRequested)
        {
            // Stopped first: held kills stay unscored, as any mutant the run didn't get to.
            return;
        }

        if (sweep.Systemic)
        {
            foreach (var h in held)
            {
                sweep.ScoreHeld(h, ledger);
            }

            return;
        }

        var t = Stopwatch.StartNew();
        using var phase = RunTrace.Phase(run, "alone");
        var noTest = held.Count(h => h.NoTest);
        var timedOut = held.Count(h => !h.Hard);
        var spun = held.Count(h => h.Spun);
        var kinds = new AloneRescoreTally(held.Count, noTest, 0, 0, 0, 0, 0, TimedOut: timedOut, Spun: spun).Kinds;
        ui.Note($"  alone     : re-scoring {held.Count} kill(s) on one lane with nothing else running — {kinds}, "
            + "beside other lanes …");
        var rescore = new WarmSweep(pool, ui, coverage, held.Select(h => h.M).ToList(), plan.TimeoutSec, suiteWallMs,
            abort, ledger, SweepKind.AloneRescore)
        {
            TracePhase = phase,
            StreakExempt = held.Where(h => h.Spun).Select(h => h.M.Id).ToHashSet(),
        };
        await rescore.RunAsync(1);
        sweep.TakeTimeouts(rescore);
        // Left once the re-score stopped on a run of real hangs: scored as first read. Not on an abort, nor when no
        // worker started to read them: nothing confirmed those kills, so they stay unscored, as any mutant the run
        // didn't get to.
        var untaken = rescore.Untaken.Select(m => m.Id).ToHashSet();
        var kept = 0;
        if (AloneRescore.KeepsUnread(rescore.StoppedOnHangs, abort.IsCancellationRequested))
        {
            foreach (var h in held.Where(h => untaken.Contains(h.M.Id)))
            {
                sweep.ScoreHeld(h, ledger);
                kept++;
            }
        }

        // Read: run alone. Not a mutant taken from the queue whose fresh worker didn't start, which never ran.
        var read = held.Where(h => !untaken.Contains(h.M.Id) && !rescore.AloneNotStarted.ContainsKey(h.M.Id)).ToList();
        var status = read.Select(h => ledger.StatusOf(h.M.Id)).ToList();
        // Killed alone by a failing test: not a hang (a deadline guard's kill included), a crash of the worker's own, or
        // an under-run, as the sweep counted them when it read them.
        var killed = status.Count(x => x == MutantStatus.Killed);
        sweep.AloneTally = new AloneRescoreTally(held.Count, noTest,
            Survived: status.Count(x => x == MutantStatus.Survived),
            TestKilled: killed - rescore.AloneHung - rescore.AloneCrashed - rescore.AloneUnderRan,
            HungAgain: rescore.AloneHung,
            Unscored: status.Count(x => x == MutantStatus.Pending),
            Kept: kept,
            NotRead: held.Count - read.Count - kept,
            Crashed: rescore.AloneCrashed,
            UnderRan: rescore.AloneUnderRan,
            TimedOut: timedOut,
            Spun: spun);
        ui.Note(
            $"  alone     : {sweep.AloneTally.Lead} in {t.Elapsed.TotalSeconds:F1}s: {sweep.AloneTally.Outcome}");
    }

    private static async Task RecheckSnapshotKillsAsync(WarmSweep sweep, ColdPhaseOutcome coldOutcome, WorkerPool pool,
        RunUi ui, CoverageData coverage, RunPlan plan, double suiteWallMs, int baselinePassed, string effHost, string tests, string testDir,
        ColdAdmission admission, ColdBudget budget, VerdictLedger ledger, Func<Mutant, string> route, TimeSpan runSoFar,
        IReadOnlySet<int> warmFirstIds, IReadOnlySet<int> offFlowIds, IReadOnlyList<Mutant> warmCovered,
        IReadOnlyList<Mutant> coldMutants, SweepEta eta, int freshSlots, CancellationToken abort, Activity? run)
    {
        var warm = sweep.SnapshotKills.Values.OrderBy(k => k.M.Id).ToList();
        var cold = coldOutcome.SnapshotKills.OrderBy(k => k.M.Id).ToList();
        // What withdrawn kills saw still says which tests write which files, so a survivor a collision passed is
        // still looked for, though they are no kills to re-decide.
        var withdrawn = sweep.SnapshotWithdrawn.ToList();
        if (!SnapshotFiles.RecheckEnabled || abort.IsCancellationRequested || warm.Count + cold.Count + withdrawn.Count == 0)
        {
            return;
        }
        if (warm.Count + cold.Count == 0)
        {
            await RecheckSnapshotSurvivorsAsync(sweep, withdrawn, new HashSet<int>(), warmCovered, coldMutants, coverage,
                plan, budget, ledger, route, TimeSpan.FromSeconds(Math.Max(60, runSoFar.TotalSeconds)), ui, eta, freshSlots,
                abort);
            return;
        }

        var t = Stopwatch.StartNew();
        using var phase = RunTrace.Phase(run, "snapshot");
        sweep.TracePhase = phase;
        ui.Note(
            $"  snapshots : {warm.Count + cold.Count} kill(s) failed on a .received. file, which lanes share — re-deciding them after the sweep …");

        // Each failing test alone first, in as many lanes as there are different files, so that nothing
        // can collide. A failure settles the kill, and most are real. What's left of the warm kills may
        // still fail another covering test, on one lane.
        var warmAlone = await sweep.RunAloneAsync(warm, plan.Workers, freshWorkers: false, abort);
        var warmLeft = warm.Where(k => !warmAlone.Failed.ContainsKey(k.M.Id)).Select(k => k.M).ToList();
        // A warm-first mutant is only through its named tests here. The recheck treats it as the
        // scoring sweep does: unscored until a cold run has replayed what ran outside a test.
        var owedCold = Channel.CreateUnbounded<Mutant>();
        if (warmLeft.Count > 0)
        {
            await new WarmSweep(
                pool,
                ui,
                coverage,
                warmLeft,
                plan.TimeoutSec,
                suiteWallMs,
                abort,
                ledger,
                SweepKind.SnapshotRecheck,
                (warmFirstIds, owedCold.Writer),
                // An off-flow kill is read a second time in a fresh worker here too, as in the scoring sweep.
                offFlowIds)
            { TracePhase = phase }
                .RunAsync(1);
        }

        owedCold.Writer.Complete();
        var warmTime = t.Elapsed;

        // One at a time: these kills get no further recheck, so they mustn't be able to collide on a
        // .received. file the way the ones being re-decided here did.
        var owed = await RunColdPhaseAsync(owedCold.Reader, ui, pool, effHost, tests, testDir, plan.Selection, baselinePassed,
            1, admission, budget, ledger, route, abort, quiet: true, trace: phase);
        // A cold run decided these, so the reports don't mark them first touch.
        foreach (var id in owed.Ran.Keys)
        {
            coldOutcome.Ran[id] = true;
        }

        // Cold kills need a fresh worker, where the mutant is the first thing to touch its code. If a
        // run finished the suite, those failures were all it had against it, so passing alone settles
        // it the other way. A run that stopped early has unanswered tests: it needs a whole suite, a few
        // at a time, where a failure could be another collision and so could a pass, which the survivors'
        // recheck below catches. Whatever is still failing then, or never named a test, runs alone.
        var coldAlone = await sweep.RunAloneAsync(cold, plan.Workers, freshWorkers: true, abort);
        Func<Mutant, string> recheckRoute = x => route(x) + ", re-decided after failing on a snapshot file";
        var unnamed = cold.Where(k => k.Failures.Count == 0).Select(k => k.M).ToList();
        var unsettled = cold.Where(k => k.Failures.Count > 0 && !coldAlone.Failed.ContainsKey(k.M.Id)).ToList();

        bool Answered(SnapshotKill k) => k.SuiteFinished && !coldAlone.NoAnswer.ContainsKey(k.M.Id);

        foreach (var k in unsettled.Where(k => Answered(k) && !abort.IsCancellationRequested))
        {
            ledger.Record(
                k.M.Id,
                MutantStatus.Survived,
                reason: $"{recheckRoute(k.M)}: the rest of the suite passed, and {string.Join(", ", k.Failures.Select(f => f.Uid))} passed alone");
        }

        var named = unsettled.Where(k => !Answered(k)).Select(k => k.M).ToList();
        await RunColdPhaseAsync(named, ui, pool, effHost, tests, testDir, plan.Selection, baselinePassed,
            Math.Min(ColdRecheckSlots, plan.ColdSlots), admission, budget, ledger, recheckRoute, abort, quiet: true,
            trace: phase);

        var unclear = unnamed.Concat(named.Where(m => ledger.StatusOf(m.Id) == MutantStatus.Killed)).ToList();
        var coldLimit = TimeSpan.FromSeconds(Math.Max(60, runSoFar.TotalSeconds));
        var coldStart = t.Elapsed;
        var left = 0;
        foreach (var m in unclear)
        {
            if (abort.IsCancellationRequested || t.Elapsed - coldStart > coldLimit)
            {
                left++;
                continue;
            }

            await RunColdPhaseAsync([m], ui, pool, effHost, tests, testDir, plan.Selection, baselinePassed, 1, admission, budget, ledger,
                recheckRoute, abort, quiet: true, trace: phase);
        }

        var overturned = warm.Concat(cold).Count(k => ledger.StatusOf(k.M.Id) == MutantStatus.Survived);
        ui.Note($"  snapshots : {overturned} of {warm.Count + cold.Count} survived, so another process caused those kills ({warmTime.TotalSeconds:F1}s warm, {(t.Elapsed - warmTime).TotalSeconds:F1}s cold)"
            + (left > 0
                ? $"; {left} cold kill(s) kept their reading, past the {coldLimit.TotalSeconds:F0}s limit"
                : ""));

        // The warm kills and the cold ones run alone above were decided with nothing else running. A cold kill
        // overturned because its failing tests passed alone wasn't: the rest of its suite ran beside other lanes,
        // and a collision there could have passed the test that should kill it. Nor was a pass among the cold
        // suites run side by side.
        var settledAlone = warm.Select(k => k.M.Id).Concat(unclear.Select(m => m.Id)).ToHashSet();
        await RecheckSnapshotSurvivorsAsync(sweep, [.. warm, .. cold, .. withdrawn], settledAlone, warmCovered, coldMutants, coverage,
            plan, budget, ledger, route, coldLimit, ui, eta, freshSlots, abort);
    }

    /// <summary>
    /// A collision passes tests as well as failing them. A run under a mutant that changes what a test writes can
    /// read back what another process wrote over it, and when that is the approved text the test passes. Nothing in
    /// that pass names a snapshot file, so the survivor looks settled. Once the kills are re-decided, each survivor
    /// covered by a snapshot test (one that failed on a <c>.received.</c> file this run) runs those tests again
    /// alone: a warm one in a lane worker, a cold one in a fresh worker started with the mutant active. A failure
    /// there is a kill, and a pass keeps the survivor.
    /// <para>
    /// Only tests that pass alone with no mutant decide anything. A cold mutant's coverage can't say which tests
    /// reach static initialization, nor can a warm-first one's say which reach what runs outside a test, so each such
    /// survivor runs every snapshot test in a fresh worker started with it active, and stops at
    /// <paramref name="limit"/> like the cold kills above. Up to <paramref name="freshSlots"/> of those workers start
    /// at once, since starting each in turn would be most of the pass, and their tests run one worker at a time.
    /// <paramref name="eta"/> counts the pass.
    /// </para>
    /// </summary>
    private static async Task RecheckSnapshotSurvivorsAsync(WarmSweep sweep, IReadOnlyList<SnapshotKill> kills,
        IReadOnlySet<int> settledAlone, IReadOnlyList<Mutant> warmCovered, IReadOnlyList<Mutant> coldMutants,
        CoverageData coverage, RunPlan plan, ColdBudget budget, VerdictLedger ledger, Func<Mutant, string> route,
        TimeSpan limit, RunUi ui, SweepEta eta, int freshSlots, CancellationToken abort)
    {
        // One file per test, standing for every file it or any test sharing one with it was seen to write: a mutant
        // can change the name a test writes to, and tests that overlap anywhere mustn't run at once.
        var parent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string Root(string x)
        {
            while (parent.GetValueOrDefault(x, x) is var up && !string.Equals(up, x, StringComparison.OrdinalIgnoreCase))
            {
                x = up;
            }
            return x;
        }

        var seen = kills.SelectMany(k => k.Failures).ToList();
        foreach (var (uid, file) in seen)
        {
            if (Root("test:" + uid) is var a && Root("file:" + file) is var b
                && !string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            {
                parent[a] = b;
            }
        }

        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (uid, _) in seen)
        {
            files.TryAdd(uid, Root("test:" + uid));
        }

        bool Open(Mutant m) => ledger.StatusOf(m.Id) == MutantStatus.Survived && !settledAlone.Contains(m.Id);

        // A warm-first mutant's survival was a cold run's verdict, which replayed what runs outside any test.
        // Its named tests don't cover that, so it rechecks as a cold mutant does.
        bool OutsideTests(Mutant m) => coverage.Map[m.Id].Contains(CoverageMap.Sentinel);

        // So does a mutant a fresh read sent on to a cold full-suite run: its survival is that run's.
        bool DecidedCold(Mutant m) => OutsideTests(m) || sweep.KillRecheckCold.ContainsKey(m.Id);

        var warm = warmCovered
            .Where(m => Open(m) && !DecidedCold(m) && coverage.Map[m.Id].Any(files.ContainsKey))
            .ToList();
        var cold = coldMutants.Concat(warmCovered.Where(DecidedCold)).Where(Open).ToList();
        if (files.Count == 0 || warm.Count + cold.Count == 0 || abort.IsCancellationRequested)
        {
            return;
        }

        var t = Stopwatch.StartNew();
        var (trusted, everyTest) = await sweep.PassingAloneAsync(
            [.. files.Keys.Order(StringComparer.Ordinal)], files, plan.Workers, abort);
        if (trusted.Count == 0)
        {
            return;
        }

        // A cold survivor runs them all in one worker, so only a set that passed that way unmutated decides it.
        var untried = everyTest.Length == 0 ? cold.Count : 0;
        if (untried > 0)
        {
            cold = [];
        }

        Func<Mutant, string> why = m => route(m) + ", run again alone after passing a test that writes a snapshot file";
        var killed = 0;
        var warmRuns = warm
            .Select(m => new SnapshotKill(
                m,
                coverage.Map[m.Id].Where(trusted.Contains).Select(u => (u, files[u])).ToList(),
                SuiteFinished: false))
            .Where(k => k.Failures.Count > 0)
            .ToList();
        var byId = warmRuns.ToDictionary(k => k.M.Id, k => k.M);
        var warmAlone = await sweep.RunAloneAsync(warmRuns, plan.Workers, freshWorkers: false, abort);
        foreach (var (id, (uid, _)) in warmAlone.Killers)
        {
            ledger.Record(id, MutantStatus.Killed, killedBy: uid, reason: $"{why(byId[id])}: {uid} failed alone");
            killed++;
        }

        var left = 0;
        var unsafeLeft = 0;
        if (cold.Count > 0)
        {
            // Every one of them runs every snapshot test, so no two runs may overlap; their workers' start-up may.
            using var oneRun = new SnapshotRunGate();
            using var starting = new SemaphoreSlim(Math.Max(1, freshSlots));
            eta.PassStarted("snapshot rechecks", cold.Count, sweep.FreshStartMs, freshSlots);
            try
            {
                bool Stop() => abort.IsCancellationRequested || t.Elapsed > limit;

                await Task.WhenAll(cold.Select(async m =>
                {
                    await starting.WaitAsync(CancellationToken.None);
                    try
                    {
                        if (Stop())
                        {
                            Interlocked.Increment(ref left);
                            return;
                        }

                        var (skipped, kill) = await sweep.FailsFreshAsync(m, everyTest, budget, oneRun, Stop);
                        if (skipped)
                        {
                            Interlocked.Increment(ref left);
                        }
                        else if (kill is { } hit)
                        {
                            ledger.Record(
                                m.Id,
                                MutantStatus.Killed,
                                killedBy: hit.Uid,
                                reason: $"{why(m)}: {hit.Uid} failed alone");
                            Interlocked.Increment(ref killed);
                        }
                    }
                    finally
                    {
                        starting.Release();
                        eta.PassFinishedOne();
                    }
                }));
            }
            finally
            {
                eta.PassEnded();
            }

            unsafeLeft = oneRun.Unsafe;
        }

        var pastLimit = left - unsafeLeft;
        ui.Note($"  snapshots : {warmRuns.Count + cold.Count - left} survivor(s) ran their snapshot tests again alone; "
            + $"{killed} failed there, so a collision had passed them ({t.Elapsed.TotalSeconds:F1}s)"
            + (pastLimit > 0
                ? $"; {pastLimit} cold survivor(s) kept their reading, past the {limit.TotalSeconds:F0}s limit"
                : "")
            + (unsafeLeft > 0
                ? $"; {unsafeLeft} cold survivor(s) kept their reading, as a worker outlived its kill and could still "
                + "write the snapshot files"
                : "")
            + (untried > 0
                ? $"; {untried} cold survivor(s) kept their reading, as the snapshot tests fail together with no mutant"
                : ""));
    }

    /// <summary>What a red baseline leaves the user to choose, the last lines of the run's failure: the failing
    /// tests by Class.Method (a test's cases are one name), then the explicit ways on — fix them, leave their classes out
    /// with --exclude-test-class, or, in a run of several suites, name the suites to run without this one. A red suite
    /// always stops the run.
    /// </summary>
    /// <param name="failed">The failed tests the coverage pass listed (<see cref="BaselineFailures.ReadFailed"/>), which
    /// can be fewer than <paramref name="failedCount"/>.</param>
    internal static List<string> RedBaselineChoices(string suite, int failedCount,
        IReadOnlyList<BaselineFailures.FailedTest> failed, bool several)
    {
        const int named = 3;
        // Class.Method: xUnit's name is qualified, TUnit's is the method's alone.
        static string Short(BaselineFailures.FailedTest t)
        {
            var name = t.Name.IndexOf('(') is > 0 and var paren ? t.Name[..paren] : t.Name;
            if (t.Class is not { Length: > 0 } cls)
            {
                return name;
            }
            var simple = cls[(cls.LastIndexOf('.') + 1)..];
            return name.StartsWith(cls + ".", StringComparison.Ordinal) ? $"{simple}.{name[(cls.Length + 1)..]}"
                : name.StartsWith(simple + ".", StringComparison.Ordinal) ? name
                    : $"{simple}.{name}";
        }

        var lines = new List<string>();
        var shorts = failed.Select(Short).ToList();
        var shown = shorts.Distinct(StringComparer.Ordinal).Take(named).ToList();
        if (shown.Count > 0)
        {
            var more = failedCount - shorts.Count(shown.Contains);
            lines.Add($"failing in {suite}: {string.Join(", ", shown)}{(more > 0 ? $", and {more:N0} more" : "")}");
        }

        var tests = failedCount == 1 ? "test" : "tests";
        lines.Add(
            $"the run stops on a red baseline. To go on, choose one and rerun (--baseline-only re-checks without mutating):");
        lines.Add($"  - fix the failing {tests}");
        var classes = failed.Select(t => t.Class).OfType<string>().Where(c => c.Length > 0)
            .Distinct(StringComparer.Ordinal).ToList();
        lines.Add(failed.Count == failedCount && failed.All(t => t.Class is { Length: > 0 }) && classes is [var only]
            ? $"  - leave them out: --exclude-test-class {ProjectPicker.Quote(only)}"
            : classes.Count > 0
                ? $"  - leave them out: --exclude-test-class <class> for each class they are in ("
                    + string.Join(", ", classes.Take(named)) + (classes.Count > named ? ", …" : "") + ")"
                : $"  - leave them out: --exclude-test-class <class> for each class they are in");
        if (several)
        {
            lines.Add($"  - leave {suite} out: name the suites to run with --test-project");
        }
        return lines;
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
        Console.Error.WriteLine(ReachedNothingMessage(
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
            Console.Error.Write(said.ToString());
            return (host, null);
        }
        var first = said.ToString().Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        first = first.StartsWith("unsupported: ", StringComparison.Ordinal) ? first["unsupported: ".Length..] : first;
        var dash = first.IndexOf(" — ", StringComparison.Ordinal);
        return (null, dash > 0 ? first[..dash] : first.Length > 0 ? first : "no host mutato has can run it");
    }

    // The types csc-mutato and fsc-mutato compile into the code under test, as a failure would name them.
    [GeneratedRegex(@"(?<![\w.])Mutato\.(MutantContext|Mutation(Loop|Stack|Timeout|Envelope)Exception)\b")]
    private static partial Regex InjectedType();

    // The injected runtime failing in the test, rather than being found by it: its frame in a stack trace, its type
    // initializer, or one of its exceptions thrown.
    [GeneratedRegex(
        @"\bat Mutato\.MutantContext\.|type initializer for 'Mutato\.|(?<![\w.])Mutato\.Mutation(Loop|Stack|Timeout|Envelope)Exception:")]
    private static partial Regex InjectedRuntimeFailed();

    // A red baseline whose failure names the injected runtime. Usually the test scanned the library's own
    // assembly (an AOT or trimming guard reading its IL, a reflection or "no new types" check) and found mutato's code
    // compiled into it; on its own the failure reads as the user's regression. When that code failed instead, it is
    // mutato's bug, and a test to keep.
    internal static string? InjectedCodeHint(IEnumerable<string> failures)
    {
        if (failures.FirstOrDefault(f => InjectedType().IsMatch(f)) is not { } failure)
        {
            return null;
        }

        var test = RunTrace.FailedTestIn(failure) ?? "a failing test";
        return InjectedRuntimeFailed().IsMatch(failure)
            ? $"{test} failed in mutato's injected runtime (Mutato.MutantContext), not in your code. If `dotnet test` "
              + "passes it, that is a mutato bug: please report it."
            : $"{test} names mutato's injected runtime (Mutato.MutantContext): the test inspected the instrumented "
              + "assembly and found the code mutato compiles into it, not yours. If `dotnet test` passes it, leave it "
              + "out with --exclude-test-class <its class>.";
    }

    /// <param name="SuiteWallMs">Measured wall time of the first (coverage) pass — one whole suite
    /// run, unmutated. This is what a cold one-shot has to redo per mutant, so it is what
    /// <see cref="ColdBudget"/> is sized from; see there for why the sum of per-test durations is
    /// not a substitute.</param>
    /// <param name="Cases">The test cases the worker announced it would run (READY): what the baseline progress
    /// line counts against, 0 when the host can't count them up front. <see cref="Passed"/> counts results.</param>
    private sealed record BaselineOutcome(int Passed, int Failed, string CovFile,
        RecheckResult? Recheck, string? RecheckFile, double SuiteWallMs, IReadOnlyList<QuirkNotice> Quirks,
        bool RecheckSkipped = false, string? WorkerHost = null, TimeSpan SuiteCpu = default, long WorkerPeakBytes = 0,
        RecheckRecord? RememberedRecheck = null, int Cases = 0, long FirstPassPeakBytes = 0);

    /// <summary>The coverage pass on a single worker: run the whole suite once against the
    /// instrumented (but inert) target, recording the baseline verdict and which tests cover
    /// each mutant (written to the returned CovFile + its sidecars — see LoadCoverage).
    /// Null (after saying why, with the worker's stderr) when the worker fails to start, or the suite
    /// crashes or hangs it.</summary>
    /// <param name="remembered">The run history's answer for the second pass, by the host the worker reports:
    /// when it gives one, the default pass isn't run.</param>
    /// <summary>Precompiles the suite's output folder (<see cref="Precompile"/>) and says what it did. Off for the
    /// run, with a note, when crossgen2 can't be had or doesn't apply; the run goes on either way. A note already in
    /// <paramref name="offSaid"/> (another suite's) isn't said again.</summary>
    private static void PrecompileSuite(Activity? run, string tests, string? testsProject, ISet<string> offSaid,
        CancellationToken ct)
    {
        var phase = RunTrace.Phase(run, "precompile");
        // The one-time crossgen2 download restores from inside the test project, so it reads the repo's NuGet.config.
        var fetchDir = testsProject is { } tp
            ? Path.Combine(Path.GetDirectoryName(tp)!, "obj", "mutato", "crossgen2")
            : Path.Combine(HistoryStore.CacheRoot(), "precompile", "fetch");
        PrecompileOutcome outcome;
        try
        {
            outcome = Precompile.Run(tests, fetchDir, HistoryStore.CacheRoot(), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            outcome = PrecompileOutcome.Skipped(ex.Message, TimeSpan.Zero);
        }
        phase?.SetTag("assemblies", outcome.Assemblies);
        phase?.SetTag("cached", outcome.FromCache);
        phase?.SetTag("compiled", outcome.Compiled);
        phase?.SetTag("failed", outcome.Failed);
        phase?.SetTag("debug", outcome.Debug);
        phase?.SetTag("fetched", outcome.Fetched);
        phase?.SetTag("off", outcome.Off);
        phase?.Stop();

        var fetched = outcome.Fetched is { } version ? $"downloaded crossgen2 {version} (once); " : "";
        if (outcome.Off is { } why)
        {
            var off = $"  precompile: off this run — {fetched}{why}";
            if (offSaid.Add(off))
            {
                SetupLog.Line(off);
            }
            return;
        }
        var left = new List<string>();
        if (outcome.Debug > 0)
        {
            left.Add($"{outcome.Debug} Debug");
        }
        if (outcome.Failed > 0)
        {
            left.Add($"{outcome.Failed} failed");
        }
        var jit = left.Count > 0 ? $", {string.Join(" + ", left)} left to the JIT" : "";
        var seconds = $"{outcome.Elapsed.TotalSeconds:F1}s";
        SetupLog.Fact(SetupFact.Precompile,
            $"  precompile: {fetched}{outcome.Assemblies} assemblies native ({outcome.FromCache} from cache, "
            + $"{outcome.Compiled} compiled{jit}) in {seconds}",
            $"{outcome.Assemblies} assemblies native "
            + RunCards.Dim($"· {outcome.FromCache} cached · {outcome.Compiled} compiled{jit} · {seconds}"));
    }

    private static async Task<BaselineOutcome?> RunBaselineAsync(WorkerPool pool, RunUi ui, string testDir,
        RecheckMode recheckMode, Activity? run, int attempt, Func<string?, RecheckRecord?>? remembered = null,
        (string? Project, TestSelection? Selection) suite = default)
    {
        ui.BaselineStarted();
        var firstPhase = RunTrace.Phase(run, "coverage.first", attempt: attempt);
        // What the coverage worker's own copy of the tests' folder holds before it starts: read again after the
        // pass, it says whether the suite writes there. The copy is held here, not by the worker, so a worker
        // killed mid-pass doesn't take it before it is read.
        using var covFolder = pool.Folder.Fresh();
        var folderBefore = OutputFolderPrint.Take(covFolder.Dir);
        var covWorker = await pool.SpawnAsync(why: "coverage", folder: covFolder);
        if (covWorker is null)
        {
            firstPhase?.Stop();
            await ui.StopAsync();
            Console.Error.WriteLine(WorkerPool.StartFailure(pool.LastStartStderr, suite.Project, suite.Selection,
                Environment.CurrentDirectory));
            return null;
        }
        var covFile = RunTemp.Current.NewFile("coverage");
        // Time the COVER round-trip only: this is the one honest measurement of "how long does this
        // suite take to run once", and the cold phase's budgets are sized from it. Started after the
        // spawn (the worker's own startup is not suite time) and stopped before the optional --recheck
        // pass, so a second pass cannot double it.
        var suiteSw = System.Diagnostics.Stopwatch.StartNew();
        var cpuBefore = covWorker.Usage()?.Cpu;
        await covWorker.SendAsync($"COVER {covFile}");
        // The worker streams throttled "PRG <completed>" heartbeats while the suite runs —
        // surface them as baseline progress (this pass runs the WHOLE suite; on slow suites
        // it is minutes of otherwise-dead air). QUIRK lines arrive just before COVERED.
        var quirks = new List<QuirkNotice>();

        void Progress(int done) => ui.BaselineProgress(done, covWorker.TestCount);

        var firstPassSilence = SuiteSilence.FirstPass;
        var firstObserver = RunTrace.ObservePass(firstPhase);
        var firstPass = await covWorker.ReadSuitePassAsync(
            CoverageResult.Parse, firstPassSilence, Progress, quirks.Add, firstObserver is null
                ? null
                : firstObserver.Line);
        var cov = firstPass.Reply;
        suiteSw.Stop();
        // How busy the suite kept a core, which sizes the default lane count (LaneSizing).
        var afterFirst = covWorker.Usage();
        var suiteCpu = afterFirst is { } first && cpuBefore is { } before ? first.Cpu - before : default;
        firstObserver?.Finish(firstPass, firstPassSilence, cov?.Passed, cov?.Failed, covFile + ".fail",
            covWorker.ReportedHost, attempt);
        // The second unmutated pass rides the SAME worker, before BYE: the point is a
        // process that has already run the suite once, and a fresh worker would defeat that.
        RecheckResult? recheckResult = null;
        string? recheckFile = null;
        // A suite quirk that could not be applied (SuiteQuirks: e.g. a Verify too old to relax its
        // unique-prefix check) leaves the suite unable to run twice in one process — the failure the
        // second pass exists to measure. Run it then even unasked: the alternative is warm verdicts
        // falsely Killed with nothing on the page saying so.
        var unappliedQuirk = quirks.FirstOrDefault(q => q.Outcome != QuirkOutcome.Applied);
        var recheck = RecheckPolicy.Runs(recheckMode, suiteSw.Elapsed);
        var recheckSkipped = recheckMode == RecheckMode.Auto && !recheck;
        // A quirk that couldn't be applied always runs the pass: that is a suite this build may not be able to run twice.
        var rememberedRecheck = recheck && unappliedQuirk is null && cov is { Failed: 0 } && remembered is not null
            ? remembered(covWorker.ReportedHost)
            : null;
        if (rememberedRecheck is not null)
        {
            recheck = false;
            run?.SetTag("recheck_remembered", rememberedRecheck.CleanStreak);
        }
        if (recheckSkipped && unappliedQuirk is null && cov is { Failed: 0 })
        {
            ui.Note($"  ! recheck : skipped — the coverage pass took {suiteSw.Elapsed.TotalSeconds:F0}s, and the second pass would"
                  + $" add as much again (default runs it only under {RecheckPolicy.AutoCeiling.TotalSeconds:F0}s). Mutants that"
                  + " only execute on first touch may read as false survivors; --recheck runs it anyway");
        }
        if ((recheck || unappliedQuirk is not null) && cov is { Failed: 0 })
        {
            ui.RecheckStarted(recheck
                ? "  second unmutated pass (recheck; --no-recheck skips it): re-running the suite in the same process …"
                : $"  second unmutated pass (as --recheck): {unappliedQuirk!.Detail} — checking the suite can run twice in one process …");
            recheckFile = RunTemp.Current.NewFile("recheck");
            var secondPhase = RunTrace.Phase(run, "coverage.second", attempt: attempt);
            try
            {
                await covWorker.SendAsync($"RECHECK {recheckFile}");
                var secondPassSilence = SuiteSilence.SecondPass(suiteSw.Elapsed);
                var secondObserver = RunTrace.ObservePass(secondPhase);
                var secondPass = await covWorker.ReadSuitePassAsync(
                    RecheckResult.Parse, secondPassSilence, Progress,
                    observe: secondObserver is null ? null : secondObserver.Line);
                recheckResult = secondPass.Reply;
                secondObserver?.Finish(secondPass, secondPassSilence, recheckResult?.Passed, recheckResult?.Failed,
                    recheckFile + ".fail", covWorker.ReportedHost, attempt);
                if (secondPass.Hung)
                {
                    covWorker.Kill("hung");
                    ui.Note($"  ! second unmutated pass hung and its worker was killed: "
                        + SuiteSilence.Describe(secondPassSilence, secondPass.Running));
                }
            }
            catch { /* a dead worker on the second pass must not lose the first pass's coverage */ }
            finally
            {
                secondPhase?.Stop();
            }
        }
        if (firstPass.Hung)
        {
            covWorker.Kill("hung");
        }

        // Both passes have run in the worker's copy, so what they wrote is there to see.
        if (cov is not null)
        {
            pool.Folder.Writes = OutputFolderPrint.Diff(folderBefore, OutputFolderPrint.Take(covFolder.Dir));
        }

        // Read after the first pass too: a second pass that hangs kills the worker, and its peak with it.
        var peakBytes = Math.Max(afterFirst?.PeakBytes ?? 0, covWorker.Usage()?.PeakBytes ?? 0);
        await covWorker.ByeAsync();
        if (cov is not { } c)
        {
            await ui.StopAsync();
            Console.Error.WriteLine(firstPass.Hung
                ? $"coverage pass hung and its worker was killed: {SuiteSilence.Describe(firstPassSilence, firstPass.Running)}. Worker stderr:"
                : "coverage pass crashed — the warm host died running the suite. Worker stderr:");
            Console.Error.WriteLine(await covWorker.StderrTailAsync() ?? "  (no stderr captured)");
            return null;
        }
        return new BaselineOutcome(c.Passed, c.Failed, covFile, recheckResult, recheckFile,
            suiteSw.Elapsed.TotalMilliseconds, quirks, recheckSkipped, covWorker.ReportedHost, suiteCpu, peakBytes,
            rememberedRecheck, covWorker.TestCount, afterFirst?.PeakBytes ?? 0);
    }

    /// <summary>A cold mutant killed by a test alone in a fresh worker started with it active: the test, what it said,
    /// and how the test was chosen, for the status reason.</summary>
    private sealed record FreshKill(string Uid, string? Detail, string How);

    /// <summary>Cold kills that were INFERRED from a run that never finished rather than observed as
    /// a test failure. Reported separately: both score Killed, but "it hung" and "a test failed" are
    /// different facts and the tail is unreadable when they look the same. Counters are private —
    /// callers increment through the methods and read the totals.</summary>
    private sealed class ColdPhaseOutcome
    {
        private int stalled, deadline, bailRechecks, countConfirmed;
        public int Stalled => stalled;
        public int Deadline => deadline;
        /// <summary>Apparent survivors from a fail-fast cold run that were re-run without it, because
        /// a torn-down session can report green (see the confirmation in the cold phase).</summary>
        public int BailRechecks => bailRechecks;
        /// <summary>Why each of <see cref="BailRechecks"/> ran: <see cref="ColdOutput.WhyRerun"/>, by count.</summary>
        public readonly ConcurrentDictionary<string, int> BailRecheckReasons = new();
        /// <summary>Green fail-fast cold runs whose summary showed the whole suite passed, so they
        /// needed no re-run.</summary>
        public int CountConfirmed => countConfirmed;
        /// <summary>Cold kills whose failure named a snapshot file: provisional until decided alone.</summary>
        public readonly ConcurrentBag<SnapshotKill> SnapshotKills = new();
        public void CountStalled() => Interlocked.Increment(ref stalled);
        public void CountDeadline() => Interlocked.Increment(ref deadline);
        public void CountBailRecheck(string why)
        {
            Interlocked.Increment(ref bailRechecks);
            BailRecheckReasons.AddOrUpdate(why, 1, (_, n) => n + 1);
        }
        public void CountCountConfirmed() => Interlocked.Increment(ref countConfirmed);
        /// <summary>Every mutant this phase ran, by id: a cold run decides its verdict.</summary>
        public readonly ConcurrentDictionary<int, bool> Ran = new();

        /// <summary>Several suites' cold phases as the run's (ADR 0002); one is itself.</summary>
        public static ColdPhaseOutcome Combine(IReadOnlyList<ColdPhaseOutcome> phases)
        {
            if (phases.Count == 1)
            {
                return phases[0];
            }

            var all = new ColdPhaseOutcome();
            foreach (var p in phases)
            {
                all.stalled += p.stalled;
                all.deadline += p.deadline;
                all.bailRechecks += p.bailRechecks;
                all.countConfirmed += p.countConfirmed;
                foreach (var (why, n) in p.BailRecheckReasons)
                {
                    all.BailRecheckReasons.AddOrUpdate(why, n, (_, had) => had + n);
                }
                foreach (var kill in p.SnapshotKills)
                {
                    all.SnapshotKills.Add(kill);
                }
                foreach (var (id, ran) in p.Ran)
                {
                    all.Ran[id] = ran;
                }
            }
            return all;
        }
    }

    // The cold phase: .cctor mutants each in a fresh test process (the warm hosts can't
    // re-run a static ctor), overlapping the warm phase, up to `slots` at once as ColdAdmission allows.
    private static Task<ColdPhaseOutcome> RunColdPhaseAsync(List<Mutant> cold, RunUi ui, WorkerPool pool, string effHost,
        string tests, string testDir, TestSelection? selection, int baselinePassed, int slots, ColdAdmission admission,
        ColdBudget budget, VerdictLedger ledger, Func<Mutant, string> route, CancellationToken abort, bool quiet = false,
        Activity? trace = null)
    {
        var queue = Channel.CreateUnbounded<Mutant>();
        foreach (var m in cold)
        {
            queue.Writer.TryWrite(m);
        }

        queue.Writer.Complete();
        return RunColdPhaseAsync(queue.Reader, ui, pool, effHost, tests, testDir, selection, baselinePassed, slots,
            admission, budget,
            ledger, route, abort, quiet, trace);
    }

    private static async Task<ColdPhaseOutcome> RunColdPhaseAsync(ChannelReader<Mutant> cold, RunUi ui, WorkerPool pool, string effHost,
        string tests, string testDir, TestSelection? selection, int baselinePassed, int slots, ColdAdmission admission, ColdBudget budget,
        VerdictLedger ledger,
        Func<Mutant, string> route,
        CancellationToken abort,
        bool quiet = false,
        Activity? trace = null,
        Func<Mutant, Activity?, Func<Task<FreshKill?>>?>? freshKill = null,
        Func<string, string?>? uidOfPrinted = null)
    {
        var outcome = new ColdPhaseOutcome();
        // Cold cooperative deadline: a one-shot subprocess has no host to call ArmDeadline, so pass
        // the budget via env and let MutantContext's cctor arm it (woven checkpoints +
        // MutationTesting.CancellationToken then work cold too). See ColdBudget for the sizing.
        //
        // Bound on draining a child's stdout/stderr after the tree-kill (see below).
        const int PipeDrainGraceMs = 5_000;

        // Fail-fast for the bare cold exec, resolved once. Empty for a ColdViaWorker host: that path
        // launches our own cold worker and never sees these args, so asking the directory would
        // advertise a bail the process could not perform (a `--host vstest` run whose test dir also
        // carries TUnit.Engine.dll).
        var execBail = TestHostRegistry.Info(effHost).ColdViaWorker
            ? Array.Empty<string>()
            : TestHostRegistry.ColdExecBailArgs(testDir);
        // The selection for the bare cold exec, resolved once: the exact classes it names (see TestSelection). A
        // ColdViaWorker host takes the selection inside its recipe instead.
        var execFilter = selection is null || TestHostRegistry.Info(effHost).ColdViaWorker
            ? Array.Empty<string>()
            : TestHostRegistry.ColdExecFilterArgs(testDir, selection, TestSelection.CandidateClasses(tests));

        var coldGate = new SemaphoreSlim(slots);
        // Fresh workers trying a cold mutant's likely killers at once, a quarter of the cold slots: enough to keep
        // the probes inside the warm phase, few enough to add no more than a lane or so of CPU each.
        var probeGate = new SemaphoreSlim(Math.Max(2, slots / 4));

        async Task RunOneMutantAsync(Mutant m)
        {
            var coldSpan = RunTrace.ColdMutant(trace, m, route);
            var admissionSpan = RunTrace.ColdAdmission(coldSpan);
            var queuedAt = Stopwatch.GetTimestamp();
            await coldGate.WaitAsync();
            var slotWait = Stopwatch.GetElapsedTime(queuedAt);
            var admitted = false;
            try
            {
                // Last run's killer, or a likely one (the cold probe), alone in a fresh process: a kill there is
                // observed like any other, and costs a test or a few where the run below costs the suite. Anything else
                // falls through to that run. A fresh worker runs one test at a time, as a lane does, so it waits for a
                // probe slot and not for the admission below, which prices every process as a whole-suite run and would
                // run the probes one at a time. Only where
                // the lanes don't fit at their expected size does it also wait for memory, as one more lane. A
                // mutant that gets no try waits for neither.
                var started = false;
                if (freshKill is not null && !abort.IsCancellationRequested)
                {
                    FreshKill? known = null;
                    try
                    {
                        if (freshKill(m, coldSpan) is { } attempt)
                        {
                            await probeGate.WaitAsync(abort);
                            var freshAdmitted = false;
                            try
                            {
                                var freshWait = await admission.AdmitFreshAsync(abort);
                                freshAdmitted = true;
                                if (freshWait >= TimeSpan.FromMilliseconds(1))
                                {
                                    coldSpan?.SetTag("fresh_memory_ms", freshWait.TotalMilliseconds);
                                }
                                if (!quiet)
                                {
                                    ui.ColdStarted(m);
                                }
                                started = true;
                                known = await attempt();
                            }
                            finally
                            {
                                if (freshAdmitted)
                                {
                                    admission.FreshFinished();
                                }
                                probeGate.Release();
                            }
                        }
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        // A try in a fresh worker can only spare the cold run, never replace its verdict: whatever
                        // went wrong, the cold run below decides, as it would have without the try.
                        coldSpan?.SetTag("fresh_error", $"{e.GetType().Name}: {e.Message}");
                        known = null;
                    }
                    if (known is not null)
                    {
                        ledger.Record(m.Id, MutantStatus.Killed, killedBy: known.Uid,
                            reason: $"{route(m)}: {known.Detail ?? "a test failed"} ({known.How}, alone in a fresh process)");
                        coldSpan?.SetTag("status", nameof(MutantStatus.Killed));
                        RunTrace.EndColdAdmission(admissionSpan, slotWait, default);
                        if (!quiet)
                        {
                            ui.ColdFinished(m, MutantStatus.Killed);
                        }
                        return;
                    }
                }

                var admissionWait = await admission.AdmitAsync(abort);
                admitted = true;
                RunTrace.EndColdAdmission(admissionSpan, slotWait, admissionWait);
                if (abort.IsCancellationRequested)
                {
                    return; // not started — stays Pending (unscored)
                }
                if (!quiet && !started)
                {
                    ui.ColdStarted(m);
                }
                else if (!quiet)
                {
                    // The fresh-worker try missed: the suite run starts its own hard-kill clock now.
                    ui.ColdSuiteStarted(m);
                }

                // What the last bare exec printed about itself, for the confirmation below.
                ColdOutput? lastOutput = null;
                // The limit that ended the last attempt, for a hang: the stall window, the deadline or the hard
                // kill. 0 when none did.
                var hangLimitMs = 0;
                // One cold attempt. Factored out because an apparent SURVIVOR from a bailing run
                // cannot be believed until its count or a plain re-run says so — see the confirmation below.
                async Task<(MutantStatus Status, string? Inferred, string? KilledBy, string? Evidence, SnapshotKill? Snapshot)> RunOneAsync(
                    bool withBail)
                {
                    hangLimitMs = 0;
                    // A copy of the tests' folder no other process has run in, removed once the attempt
                    // is over (after its process, which is disposed first).
                    using var folder = pool.Folder.Fresh();
                    ProcessStartInfo psi;
                    if (TestHostRegistry.Info(effHost).ColdViaWorker)
                    {
                        // Run the suite through a fresh mutato cold worker (the test selection rides along
                        // inside the recipe) rather than `dotnet exec tests.dll`. Required for VSTest,
                        // whose test app has an EMPTY auto-generated Main — a bare exec would run
                        // nothing, exit 0, and score every cold mutant Survived. Preferred everywhere
                        // else because a bare exec keeps mutato out of the loop: it cannot stop at the
                        // first failure, and it cannot tell a hung suite from a slow one.
                        psi = pool.ColdRunPsi(folder);
                    }
                    else
                    {
                        // From its folder, as a worker starts: a test that writes beside itself writes into the copy.
                        psi = new ProcessStartInfo("dotnet")
                        {
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            WorkingDirectory = folder.Dir,
                        };
                        psi.ArgumentList.Add("exec");
                        psi.ArgumentList.Add(folder.Tests);
                        foreach (var a in execFilter)
                        {
                            psi.ArgumentList.Add(a);
                        }

                        // Bail on the first failure. The bare exec cannot be stopped by us mid-suite, but
                        // the runner can stop itself, and everything after the first failing test is time
                        // spent to learn nothing. On a suite whose cold mutants mostly die this is the
                        // difference between a full suite each and a couple of
                        // seconds each. Dropped on the confirmation pass, which must be exhaustive.
                        if (withBail)
                        {
                            foreach (var a in execBail)
                            {
                                psi.ArgumentList.Add(a);
                            }
                        }
                    }

                    psi.Environment["MUTANT_ACTIVE_ID"] = m.Id.ToString();
                    psi.Environment["MUTANT_DEADLINE_MS"] = budget.DeadlineMs.ToString();
                    TestHostEnv.Scrub(psi);
                    IdBases.ApplyTo(psi, pool.IdBases);
                    var viaWorker = TestHostRegistry.Info(effHost).ColdViaWorker;
                    // Only our cold worker acts on this (a bare exec has nothing watching), and only when the
                    // baseline had timings to size the window from.
                    if (budget.StallMs > 0 && viaWorker)
                    {
                        psi.Environment["MUTANT_STALL_MS"] = budget.StallMs.ToString();
                    }

                    var attempt = RunTrace.ColdAttempt(
                        coldSpan,
                        m.Id,
                        // Our cold worker always stops at the first failure; a bare exec only when it was
                        // handed the fail-fast arguments.
                        viaWorker || (withBail && execBail.Length > 0),
                        viaWorker);
                    using var cp = Process.Start(psi)!;
                    attempt?.SetTag("pid", cp.Id);
                    pool.Cpu.Track(cp, cold: true);
                    var so = cp.StandardOutput.ReadToEndAsync();
                    // Stderr is read line by line so our cold worker's killed-by line is caught
                    // the moment it is written: a descendant still holding the pipe open past the
                    // bounded drain below would otherwise take the attribution down with the drain.
                    var killerGate = new object();
                    (string Uid, string? Detail, string? SnapshotFile)? killer = null;
                    var snapshotFailures = new List<(string Uid, string File)>();
                    var suiteFinished = false;
                    (int Passed, int Failed)? testsRun = null;
                    string? stallLine = null;
                    var se = Task.Run(async () =>
                    {
                        try
                        {
                            string? line;
                            while ((line = await cp.StandardError.ReadLineAsync()) is not null)
                            {
                                if (ColdVerdict.ParseKilledBy(line) is { } k)
                                {
                                    lock (killerGate)
                                    {
                                        killer ??= k;
                                        if (k.SnapshotFile is { } file)
                                        {
                                            snapshotFailures.Add((k.Uid, file));
                                        }
                                    }
                                }
                                else if (line == ColdVerdict.SuiteFinishedLine)
                                {
                                    lock (killerGate)
                                    {
                                        suiteFinished = true;
                                    }
                                }
                                else if (ColdVerdict.ParseTestsRun(line) is { } count)
                                {
                                    lock (killerGate)
                                    {
                                        testsRun = count;
                                    }
                                }
                                else if (line.StartsWith(ColdVerdict.StallLinePrefix, StringComparison.Ordinal))
                                {
                                    lock (killerGate)
                                    {
                                        stallLine = line;
                                    }
                                }
                            }
                        }
                        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
                        {
                            // The process was disposed under a reader the drain stopped waiting for.
                        }
                    });
                    // Async wait — a blocking WaitForExit here would run INLINE on the spawning
                    // thread (the async lambda has not yielded yet) and serialize the whole pool.
                    // The backstop CTS is linked to the abort token so a Ctrl-C kills in-flight
                    // cold subprocesses NOW instead of letting them run out their suites; an
                    // abort-triggered kill stays Pending — the exit was ours, not a verdict.
                    using var killAt = CancellationTokenSource.CreateLinkedTokenSource(abort);
                    killAt.CancelAfter(budget.HardKillMs);
                    MutantStatus status;
                    string? inferred = null, evidence = null;
                    var hardKilled = false;
                    try
                    {
                        await cp.WaitForExitAsync(killAt.Token);
                        // A non-zero exit during an abort is ambiguous — a terminal-delivered
                        // Ctrl-C SIGINTs the subprocess too — so it stays Pending, never a
                        // claimed kill. Exit 0 (the full suite ran green) is still trustworthy.
                        status = cp.ExitCode != 0
                            ? abort.IsCancellationRequested ? MutantStatus.Pending : MutantStatus.Killed
                            : MutantStatus.Survived;
                        // A mutant that hung and gave up on itself is a HANG, not a plain kill. Same
                        // verdict either way, but the report should say which — an anonymous cold kill
                        // would make a slow cold tail unreadable.
                        if (status == MutantStatus.Killed)
                        {
                            if (cp.ExitCode == ColdVerdict.Stalled)
                            {
                                outcome.CountStalled();
                                inferred = "stalled (no test completed inside the stall window)";
                                hangLimitMs = budget.StallMs;
                                evidence = $"stalled — no test completed inside the {budget.StallMs} ms stall window";
                            }
                            else if (cp.ExitCode == ColdVerdict.Incomplete)
                            {
                                outcome.CountDeadline();
                                inferred = "ran past the cold deadline";
                                hangLimitMs = budget.DeadlineMs;
                                evidence = $"ran past the {budget.DeadlineMs} ms cold deadline";
                            }
                            else
                            {
                                // The exit-code contract is our cold worker's; a bare exec's runner has
                                // its own (MTP's 3 is an aborted session, not empty discovery), so only
                                // the code both agree on — 2, a failed test — is read for one.
                                evidence = cp.ExitCode switch
                                {
                                    ColdVerdict.TestFailed => "a test failed",
                                    ColdVerdict.DiscoveryEmpty when TestHostRegistry.Info(effHost).ColdViaWorker =>
                                        "discovery found no tests",
                                    _ => $"the test run exited {cp.ExitCode}",
                                };
                            }
                        }
                        else if (status == MutantStatus.Survived)
                        {
                            evidence = "the full suite passed";
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        hardKilled = true;
                        status = abort.IsCancellationRequested ? MutantStatus.Pending : MutantStatus.Killed;
                        if (status == MutantStatus.Killed)
                        {
                            inferred = "hard-killed at the cold budget";
                            hangLimitMs = budget.HardKillMs;
                            evidence = $"hard-killed at the {budget.HardKillMs} ms cold budget";
                        }
                    }
                    // The attempt is decided. Kill the whole tree (best-effort) and BOUND the
                    // stdout/stderr drain: a child that outlived the one-shot still holding the
                    // pipe open — e.g. an ASP.NET in-memory host a mutant kept from disposing —
                    // would otherwise hang `ReadToEnd` forever and stall the entire cold phase. Tree-kill
                    // reaps a still-attached child; the bounded drain covers one already reparented past it.
                    try
                    {
                        cp.Kill(entireProcessTree: true);
                    }
                    catch { }
                    await Task.WhenAny(Task.WhenAll(so, se), Task.Delay(PipeDrainGraceMs));
                    // Only a green run is read, and only all of it: a drain cut short by the grace above
                    // may have lost the summary, and then there is nothing to read.
                    lastOutput = null;
                    if (!viaWorker && status == MutantStatus.Survived && so.IsCompletedSuccessfully)
                    {
                        try
                        {
                            lastOutput = ColdOutput.Parse(so.Result);
                        }
                        catch (Exception)
                        {
                            // This reads whatever a suite printed; unreadable is the same as absent.
                        }
                    }
                    // Our own cold workers name the test that failed; a bare exec cannot, and
                    // its kill stays attributed to the exit code alone.
                    (string Uid, string? Detail, string? SnapshotFile)? named;
                    SnapshotKill? namedSnapshots;
                    lock (killerGate)
                    {
                        named = killer;
                        namedSnapshots = snapshotFailures.Count > 0
                            ? new SnapshotKill(m, snapshotFailures.ToList(), suiteFinished)
                            : null;
                        if (attempt is not null)
                        {
                            RunTrace.EndColdAttempt(attempt, status, hardKilled, hardKilled ? null : cp.ExitCode, abort.IsCancellationRequested,
                                testsRun, named?.Uid, named?.Detail, stallLine,
                                !viaWorker && so.IsCompletedSuccessfully ? so.Result : null);
                        }
                    }
                    if (status == MutantStatus.Killed && inferred is null && named is { } by)
                    {
                        return (status, null, by.Uid, by.Detail ?? "a test failed", namedSnapshots);
                    }
                    // A bare exec names no test, but its runner prints the failure.
                    var printed = status == MutantStatus.Killed && inferred is null && so.IsCompletedSuccessfully
                        && SnapshotFiles.NameIn(so.Result) is not null;
                    // ... and the test it failed on, which names the kill when it resolves to one of this run's tests.
                    // Read apart from lastOutput, which is only ever a green run's.
                    string? printedKiller = null;
                    if (!viaWorker && status == MutantStatus.Killed && inferred is null && uidOfPrinted is not null
                        && so.IsCompletedSuccessfully)
                    {
                        try
                        {
                            printedKiller = ColdOutput.Parse(so.Result).FirstFailed is { } ff ? uidOfPrinted(ff) : null;
                        }
                        catch (Exception)
                        {
                            // Unreadable output names nobody; the kill stands on the exit code.
                        }
                    }
                    return (status, inferred, printedKiller, evidence, printed
                        ? new SnapshotKill(m, [], SuiteFinished: false)
                        : null);
                }

                var (status, inferred, killedBy, evidence, snapshot) = await RunOneAsync(withBail: execBail.Length > 0);
                // The warm loop's invariant, spelled for a process (WarmHostLoop's fail-fast rerun,
                // MtpHost.FailFastMayDropFailure): a fail-fast abort can tear the session down before
                // the failing result reaches the consumer AND before the EXIT CODE reflects it, which
                // reads here as a clean green — a spurious SURVIVED. The warm path notices via
                // `Passed < requested`; here the runner's own summary gives the same count, and a run
                // that passed as many tests as the baseline, failing none, dropped nothing. Anything
                // less certain (no summary, a short or different count) is re-run exhaustively. Kills
                // (non-zero) are never ambiguous — a bail cannot invent a failure — so they are never
                // re-run.
                if (execBail.Length > 0 && status == MutantStatus.Survived && !abort.IsCancellationRequested)
                {
                    var why = lastOutput is null ? "no test summary" : lastOutput.WhyRerun(baselinePassed);
                    coldSpan?.SetTag("bail_recheck", why ?? "skipped: the whole suite passed");
                    if (why is null)
                    {
                        outcome.CountCountConfirmed();
                    }
                    else
                    {
                        outcome.CountBailRecheck(why);
                        (status, inferred, killedBy, evidence, snapshot) = await RunOneAsync(withBail: false);
                    }
                }

                // A hang's limit against what a clean cold run is expected to take.
                ledger.Record(m.Id, status, inferredReason: inferred, killedBy: killedBy,
                    reason: evidence is null ? null : $"{route(m)}: {evidence}",
                    overrun: inferred is null ? 0 : RunHistory.Overrun(hangLimitMs, budget.ExpectedRunMs));
                coldSpan?.SetTag("status", status.ToString());
                coldSpan?.SetTag("inferred", inferred);
                if (snapshot is not null)
                {
                    outcome.SnapshotKills.Add(snapshot);
                }
                if (!quiet)
                {
                    ui.ColdFinished(m, status);
                }
            }
            catch (OperationCanceledException) when (abort.IsCancellationRequested)
            {
                // Aborted while waiting for a probe slot: not started, so it stays Pending (unscored).
            }
            finally
            {
                coldSpan?.Stop();
                if (admitted)
                {
                    admission.Finished();
                }
                coldGate.Release();
            }
        }

        var running = new List<Task>();
        await foreach (var m in cold.ReadAllAsync())
        {
            outcome.Ran[m.Id] = true;
            running.Add(RunOneMutantAsync(m));
        }

        await Task.WhenAll(running);
        return outcome;
    }

    private sealed record PhaseTimes(TimeSpan Build, TimeSpan Coverage, TimeSpan Warm, TimeSpan Total, TimeSpan Audit);

    /// <summary>The presentation-time extras the report tail needs BESIDES the outcome — plan
    /// flags, phase timings, sweep mechanics, trust findings. The verdicts themselves are only
    /// ever read from the <see cref="RunOutcome"/>.</summary>
    private sealed record ReportContext(
        RunPlan Plan,
        Dictionary<int, string[]> CovMap,
        SweepStats Sweep,
        List<Mutant> WarmCovered,
        int ColdCount,
        string TargetFileName,
        PhaseTimes Times,
        bool Aborted,
        IsolationAudit? Audit,
        FirstTouchScan FirstTouch,
        ColdPhaseOutcome Cold,
        InstrumentationRecovery? Recovery = null,
        BindRecurrence Binds = default,
        // The audit sweep's drift-watch counters, kept apart from <see cref="Sweep"/> because the
        // sweep-mechanics rows are about the primary sweep. The trust banner adds the two: it
        // speaks about the run, and <see cref="Binds"/> is already counted pool-wide.
        WarmRecycles AuditRecycles = default,
        // Mutants also hit outside any test, tried warm on their named tests first.
        IReadOnlyList<Mutant>? WarmFirst = null,
        // How many of WarmFirst are there for a hit under a type initializer, not one outside any test.
        int TypeInitFirst = 0,
        // Mutants hit off their test's flow and attributed to the running test, decided warm.
        IReadOnlyList<Mutant>? OffFlow = null,
        // Verdicts taken from the run history without re-running them.
        ReuseSummary? Reuse = null,
        // The target files the tests compile their own copy of, as one sentence.
        string? Linked = null,
        // The coverage pass's seconds when the default recheck skipped itself for them, else 0.
        double RecheckSkippedS = 0,
        // Which target a mutant belongs to, in a run with several (ADR 0002); null for a run's only target.
        Func<Mutant, string>? TargetOf = null,
        // Every suite's first-touch scan, in a run with several (ADR 0002); null for a run's only suite, whose scan is
        // FirstTouch.
        IReadOnlyList<FirstTouchScan>? FirstTouches = null,
        // Each suite's warm sweep for the MUTATE_TIMING dump, in a run with several; null for a run's only suite.
        IReadOnlyList<SuiteTiming>? Timings = null,
        // Every mutant the build made, in scope or not: a detached run's mutant handles are keyed over it.
        IReadOnlyList<Mutant>? KeyCatalog = null,
        // Each test's unmutated duration, from every suite's coverage pass (the first suite's, for a uid two share).
        IReadOnlyDictionary<string, double>? Baselines = null,
        // The tests the reports name, by suite.
        ReportTests? Tests = null)
    {
        /// <summary>Each mutant's covering tests as the reports list them: the "*" of a hit with no test running names
        /// no test.</summary>
        public Dictionary<int, string[]> ReportedCoverage() => CovMap.ToDictionary(kv => kv.Key,
            kv => kv.Value.Where(u => u != CoverageMap.Sentinel
                && !u.EndsWith(": " + CoverageMap.Sentinel, StringComparison.Ordinal)).ToArray());
    }

    /// <summary>One suite's warm sweep as the timing dump reads it: its own ledger, budgets and covering tests.</summary>
    private sealed record SuiteTiming(string Suite, IReadOnlyList<Mutant> WarmCovered, VerdictLedger Ledger,
        SweepStats Stats, IReadOnlyDictionary<int, string[]> CovMap);

    // The report tail: rendering only. The verdict arithmetic lives in RunOutcome (computed by
    // the ledger's snapshot, unit-tested in Cli.Tests), and all four sinks — the stdout summary,
    // the HTML report, the Stryker JSON and the MUTATE_TIMING TSV — consume that one outcome, so
    // they cannot disagree. Returns the process exit code — see ExitCodes: survivors alone exit
    // 0; only a score below thresholds.break exits 2.
    private static int Report(RunUi ui, RunOutcome outcome, ReportContext ctx)
    {
        var (plan, sweep, t) = (ctx.Plan, ctx.Sweep, ctx.Times);
        ui.Report("");
        if (ctx.Aborted)
        {
            ui.Report(
                $"  ! run aborted — partial results below; {outcome.Pending} of {outcome.Scored} mutants were never scored");
        }
        // The HTML report is the default artifact (.mutato/reports/mutation-report.html
        // unless --html points elsewhere; --no-html opts out). With it on, per-mutant
        // detail (survivor diffs, the hard-kill tail) moves off stdout — the report is
        // where mutants are read; --no-html keeps the full dumps (CI logs with no
        // artifact store). Nothing is created on disk until the report is written below.
        var htmlPath = plan.NoHtml
            ? null
            : plan.Html ?? RunReporter.Current?.DefaultHtmlReport
                ?? MutatoDir.DefaultHtmlReportPath(Directory.GetCurrentDirectory());
        // Every suite's scan (ADR 0002): the suite is idempotent only if each that ran its second pass is, and the trust
        // banner speaks for the scan that has the most to say.
        var scans = ctx.FirstTouches ?? [ctx.FirstTouch];
        var ranScans = scans.Where(f => f.Ran && !f.Unsupported).ToList();
        // A leak that spreads speaks over one confined to a class or two.
        var failing = ranScans.Where(f => !f.Idempotent).ToList();
        var trustScan = failing.FirstOrDefault(f => f.Leak is null)
            ?? failing.FirstOrDefault()
            ?? scans.FirstOrDefault(f => f.Remembered is not null)
            ?? scans[0];
        ui.Verdicts(outcome);
        ui.Summary(new RunSummary(
            Scored: outcome.Scored, Killed: outcome.Killed, TimeoutCoop: sweep.TimeoutKilled, TimeoutHard: sweep.CrashKilled,
            Survived: outcome.Survived, NoCoverage: outcome.NoCoverage,
            Score: outcome.Score, ThresholdBreak: plan.ThresholdBreak, ThresholdHigh: plan.Config.Thresholds?.High,
            Workers: Math.Max(plan.Workers, sweep.LanesMax), Respawns: sweep.Respawns, WarmCovered: ctx.WarmCovered.Count,
            MsPerMutant: ctx.WarmCovered.Count > sweep.CrashKilled
                ? sweep.WarmMs / Math.Max(1, ctx.WarmCovered.Count - sweep.CrashKilled)
                : 0,
            Cold: ctx.ColdCount,
            BuildS: t.Build.TotalSeconds, CoverageS: (t.Coverage - t.Build).TotalSeconds,
            WarmS: (t.Warm - t.Coverage).TotalSeconds,
            ColdS: ctx.ColdCount > 0 ? (t.Total - t.Warm - t.Audit).TotalSeconds : 0, TotalS: t.Total.TotalSeconds,
            HardUnguarded: sweep.HardKills.Count(h => h.Ceiling == 0), HardGuarded: sweep.HardKills.Count(
                h => h.Ceiling > 0),
            DataKilled: outcome.DataKilled, DataDenom: outcome.DataDenom,
            AuditS: t.Audit.TotalSeconds, AuditSampled: ctx.Audit?.Sampled ?? 0, AuditDiverged: ctx.Audit?.Divergences.Count ?? 0,
            AuditFlaky: ctx.Audit?.Flaky.Count ?? 0,
            SuiteIdempotent: ranScans.Count > 0 ? ranScans.All(f => f.Idempotent) : null,
            FirstTouchFound: scans.Sum(f => f.Found), FirstTouchRerouted: scans.Sum(f => f.Rerouted),
            CandidatesCollected: ctx.Recovery?.Collected ?? 0, CandidatesKept: ctx.Recovery?.Kept ?? 0,
            CandidateFilesReverted: ctx.Recovery?.RevertedFiles ?? 0,
            HtmlPath: htmlPath is { } h
                ? Path.GetRelativePath(Directory.GetCurrentDirectory(), h) is { } rel && !rel.StartsWith(
                    "..",
                    StringComparison.Ordinal) ? rel : h
                : null,
            Aborted: ctx.Aborted,
            Untested: outcome.UntestedByFile(),
            FluentGrouped: MutantIdioms.FluentGroups(outcome.Survivors).Sum(g => g.Count()),
            RecheckSkippedS: ctx.RecheckSkippedS,
            Unverified: outcome.Unverified,
            Leak: failing is [{ Leak: { } leak }] ? leak : null,
            SystemicHardKills: sweep.SystemicHardKills,
            Alone: sweep.Alone));
        if (ctx.Audit is { Clean: false } bad)
        {
            // Name the mutants. "Some verdicts are unreliable" is not actionable; "these ones flipped,
            // and here is the code they sit in" points straight at the shared state doing it — the
            // divergences cluster in whatever type caches at first touch.
            ui.Report("");
            ui.Report(
                $"  ! isolation audit: {bad.Divergences.Count} of {bad.Sampled} re-decided mutants changed verdict between passes.");
            ui.Report(
                "    Only the execution order changed, so these verdicts are not reproducible. Causes seen so far:");
            ui.Report("      · state in the code under test (or a dependency) that outlives one mutant — a cache, a");
            ui.Report("        singleton, a Lazy<T> populated at first touch (see the CSLA case in the doc below);");
            ui.Report("      · genuinely concurrent code whose outcome races (Polly.Core's pooled CompareExchange);");
            ui.Report("      · a test whose input is random, so the mutant is only sometimes observable.");
            ui.Report(
                "    Only the first is mutato's to fix; the other two are properties of the suite. Either way the");
            ui.Report("    verdict below is a coin flip, so treat it as unknown rather than as evidence:");
            foreach (var d in bad.Divergences.OrderBy(d => d.Mutant.Location).Take(20))
            {
                // A recheck after the audit (a shared failure, a snapshot file) can re-decide a mutant it sampled.
                var reported = outcome.StatusOf(d.Mutant);
                ui.Report(
                    $"      #{d.Mutant.Id,-5} {d.Mutant.Location,-32} {d.First} → {d.Second}   ({d.Mutant.Operator})"
                    + (reported != d.First ? $"   reported {reported}: re-decided after the audit" : ""));
            }
            if (bad.Divergences.Count > 20)
            {
                ui.Report($"      … and {bad.Divergences.Count - 20} more");
            }
            ui.Report(
                "    The audit observes, it does not re-score: reported verdicts are the first pass's, unless a recheck after it "
                + "re-decided one, as marked.");
            ui.Report("    See docs/REALWORLD-CSLA-ISOLATION.md for the mechanisms and the mitigations.");
        }
        if (ctx.Audit is { Flaky.Count: > 0 } fl)
        {
            // Separate voice on purpose: these flipped because their verdict was INFERRED from a
            // budget rather than observed from a test, so they say nothing about leaked state. Still
            // worth naming — a mutant parked on its budget boundary makes the score wobble run to
            // run, which is a timeout-tuning problem (or a real hang worth a cooperative hook).
            ui.Report("");
            ui.Report(
                $"  note      : {fl.Flaky.Count} audited mutant(s) flipped on timing, not isolation — verdict inferred from a budget, not observed:");
            foreach (var d in fl.Flaky.OrderBy(d => d.Mutant.Location).Take(10))
            {
                ui.Report(
                    $"      #{d.Mutant.Id,-5} {d.Mutant.Location,-32} {d.First} → {d.Second}   ({d.InferredReason})");
            }
        }
        if (sweep.Requeued > 0)
        {
            // Passed-count gate: would-be survivors whose covering tests under-ran the coverage set
            // (test-id drift). Each was re-checked once; those still short were scored Killed,
            // not Survived. Surfaced so a systematic drift is visible, not a silent score shift.
            ui.Report(
                $"  note      : {sweep.Requeued} would-be survivor(s) re-checked (covering tests under-ran); {sweep.UnderRanKilled} still short → scored Killed, not Survived (possible test-id drift)");
        }
        // The drift watch fired. Said out loud because a silently-absorbed slowdown inflates
        // the score — and because these counters
        // are the surface the CI guard asserts stay at zero. Two lines, not one, because the two
        // halves fire independently: requeue-once is unconditional on a coop-timeout, so a
        // squeeze produces requeues with no recycle at all.
        var rec = ctx.Sweep.Recycles;
        if (rec.Drift + rec.Burst > 0)
        {
            ui.Report($"  note      : drift watch recycled {rec.Drift + rec.Burst} warm worker(s) mid-sweep "
                + $"({rec.Drift} on sustained rerun drift, {rec.Burst} on a burst of timeouts across distinct mutants). "
                + "No budget was moved.");
        }

        if (rec.Requeued > 0)
        {
            ui.Report($"  note      : {rec.Requeued} timed-out mutant(s) re-scored once later in the sweep; "
                + $"{AloneRescore.AfterRequeue}. No budget was moved.");
        }
        // The totals behind the one live note above. The band this covers is the QUIET one —
        // a run can pile up ten thousand failed binds without the drift watch's 500 ms tolerance
        // ever clearing, which is precisely the case CI has a guard for.
        if (ctx.Binds is { Workers: > 0 } binds)
        {
            ui.Report($"  note      : {binds.Workers} warm worker(s) repeatedly failed to bind an assembly "
                + $"(worst: {binds.WorstName}, at least {binds.WorstCount:N0} times). Nothing caches a failed bind, so this "
                + "costs wall time and, at scale, fabricated timeout kills. Usually a version skew — no "
                + "verdict was changed and no worker was recycled on this account.");
        }
        if (ctx.Cold.Stalled > 0 || ctx.Cold.Deadline > 0)
        {
            // Same verdict as any other cold kill, different fact. A stall means the suite went
            // silent — no test failed, nothing completed — which is a mutant hanging where the woven
            // checkpoints cannot reach it, and worth knowing about rather than filing under "killed".
            var parts = new List<string>();
            if (ctx.Cold.Stalled > 0)
            {
                parts.Add($"{ctx.Cold.Stalled} stalled (no test completed inside the stall window)");
            }
            if (ctx.Cold.Deadline > 0)
            {
                parts.Add($"{ctx.Cold.Deadline} ran past the cold deadline");
            }
            ui.Report(
                $"  note      : {string.Join(", ", parts)} → scored Killed on an inferred verdict, not an observed failure");
        }
        if (!ctx.Aborted && ctx.WarmFirst is { Count: > 0 } warmFirst)
        {
            ui.Report(ctx.TypeInitFirst == 0
                ? $"  note      : {warmFirst.Count} mutant(s) also hit outside any test ran warm first: "
                    + $"{warmFirst.Count - ctx.Sweep.ColdConfirmations} killed there and again in a fresh worker, "
                    + $"{ctx.Sweep.ColdConfirmations} went on to a cold full-suite run, the only thing that replays what ran "
                    + $"outside a test ({ctx.Sweep.WarmFirstRechecks} kill(s) read twice)."
                // The type-initializer ones: a warm kill stands, and only the cold run runs every test that
                // reads what the initializer built.
                : $"  note      : {warmFirst.Count} mutant(s) also hit outside any test or run under a type initializer "
                    + $"({ctx.TypeInitFirst}) ran warm first: {warmFirst.Count - ctx.Sweep.ColdConfirmations} killed there, "
                    + $"{ctx.Sweep.ColdConfirmations} went on to a cold full-suite run, the only thing that replays what ran "
                    + $"outside a test or every test that reads what an initializer built ({ctx.Sweep.WarmFirstRechecks} "
                    + "kill(s) read twice in a fresh worker).");
        }
        if (ctx.Cold.CountConfirmed > 0)
        {
            ui.Report($"  note      : {ctx.Cold.CountConfirmed} cold run(s) came back green under fail-fast and passed as many "
                + "tests as the baseline, failing none, so they were called survivors without a re-run.");
        }
        if (!ctx.Aborted && ctx.OffFlow is { Count: > 0 } offFlow)
        {
            ui.Report($"  note      : {offFlow.Count} mutant(s) hit where their test's async flow doesn't reach "
                + "(a pool thread under ExecutionContext.SuppressFlow) were run warm on the test the host was running "
                + $"then, with no cold run ({ctx.Sweep.OffFlowRechecks} kill(s) read twice in a fresh worker).");
        }
        if (ctx.Cold.BailRechecks > 0)
        {
            var why = string.Join("; ", ctx.Cold.BailRecheckReasons.OrderByDescending(r => r.Value).ThenBy(r => r.Key)
                .Select(r => $"{r.Value}× {r.Key}"));
            ui.Report($"  note      : {ctx.Cold.BailRechecks} cold run(s) came back green under fail-fast and were re-run "
                + $"without it before being called survivors ({why}) — a torn-down session can report green, and "
                + "without a full count only the exhaustive re-run is definitive. Kills were not re-run; a bail "
                + "cannot invent a failure.");
        }

        if (sweep.HardKills.Count > 0 && htmlPath is null)
        {
            ui.Report($"  hard-kill tail: {sweep.HardKills.Count(h => h.Ceiling == 0)} unguarded (envelope guard off: no covering test declared a Mutato.Testing budget), " +
                $"{sweep.HardKills.Count(h => h.Ceiling > 0)} guarded but under the envelope ceiling");
            foreach (var (m, _) in sweep.HardKills.OrderBy(h => h.M.Id))
            {
                ui.Report(
                    $"    #{m.Id,-4} {m.Location,-44} {m.Operator,-12} budget {sweep.BudgetOf.GetValueOrDefault(m.Id)}ms, {ctx.CovMap.GetValueOrDefault(m.Id)?.Length ?? 0} covering  {m.Symbol}");
            }
        }
        // Per-mutant timing dump (warm phase) for tail/variance analysis.
        if (Environment.GetEnvironmentVariable("MUTATE_TIMING") is
            {
                Length: > 0
            } suitesTimingFile && ctx.Timings is { } suites)
        {
            // A row per suite and mutant, each with what that suite's sweep budgeted, took and decided (ADR 0002).
            File.WriteAllLines(suitesTimingFile, suites
                .SelectMany(st => st.WarmCovered.Select(m => (st, m, v: st.Ledger[m.Id])))
                .OrderByDescending(x => x.v.Millis)
                .Select(x => $"{x.st.Suite}\t{x.m.Id}\t{x.m.Location}\t{x.m.Operator}\t"
                    + $"{x.st.CovMap.GetValueOrDefault(x.m.Id)?.Length ?? 0}\t{x.st.Stats.BudgetOf.GetValueOrDefault(x.m.Id)}\t"
                    + $"{x.v.Millis}\t{x.v.Status}\t{(x.st.Stats.HardKills.Any(h => h.M.Id == x.m.Id) ? "HARD" : "")}")
                .Prepend("suite\tid\tlocation\toperator\tcovering\tbudgetMs\telapsedMs\tstatus\thardKill"));
            ui.Report($"  timing TSV: {suitesTimingFile}");
        }
        else if (Environment.GetEnvironmentVariable("MUTATE_TIMING") is { Length: > 0 } timingFile)
        {
            var hardIds = sweep.HardKills.Select(h => h.M.Id).ToHashSet();
            File.WriteAllLines(timingFile, ctx.WarmCovered
                .OrderByDescending(m => outcome.Of(m).Millis)
                .Select(
                    m => $"{m.Id}\t{m.Location}\t{m.Operator}\t{ctx.CovMap.GetValueOrDefault(m.Id)?.Length ?? 0}\t{sweep.BudgetOf.GetValueOrDefault(m.Id)}\t{outcome.Of(m).Millis}\t{outcome.StatusOf(m)}\t{(hardIds.Contains(m.Id) ? "HARD" : "")}")
                .Prepend("id\tlocation\toperator\tcovering\tbudgetMs\telapsedMs\tstatus\thardKill"));
            ui.Report($"  timing TSV: {timingFile}");
        }

        Dictionary<int, string[]>? reportedCoverage = null;
        var survivors = outcome.Survivors.ToList();
        if (survivors.Count > 0 && htmlPath is null)
        {
            // No HTML artifact: the per-survivor source-diff dump stays on stdout (CI logs
            // with no artifact store). With HTML on, the summary's report row is the pointer.
            ui.Report($"\n  {survivors.Count} surviving mutants (test gaps):");
            ui.Report(MutantPresenter.RenderReport(survivors, outcome));
        }
        if (outcome.Unverified > 0 && htmlPath is null)
        {
            // Apart from the test gaps above: not one until a fresh process decides it, but named, so a scoped run
            // (--filter/--files) can be pointed at them.
            ui.Report($"\n  {RunOutcome.UnverifiedNote(outcome.Unverified)} (not in the score; a scoped run decides "
                + "them):");
            ui.Report(MutantPresenter.RenderReport(outcome.UnverifiedSurvivors.ToList(), outcome));
        }
        if (plan.Json is { } jf)
        {
            WriteArtifact(jf, ReportSchema.BuildReport(
                outcome, plan.Config.Thresholds?.High, plan.ThresholdBreak, reportedCoverage ??= ctx.ReportedCoverage(),
                ctx.Tests, ctx.TargetOf));
            ui.Report($"  Stryker JSON: {jf}");
        }
        if (htmlPath is { } hf)
        {
            // The default path lands inside .mutato/ — created (with its self-hiding
            // .gitignore) only now that a report is actually being written.
            if (plan.Html is null)
            {
                MutatoDir.EnsureCreated(Directory.GetCurrentDirectory());
            }
            // The summary's report row is the on-screen pointer; just write the file.
            WriteArtifact(hf, HtmlReport.Render(outcome, ctx.TargetFileName, reportedCoverage ??= ctx.ReportedCoverage(),
                TrustNotesOf(),
                ctx.TargetOf,
                ctx.Tests,
                noScore: sweep.SystemicHardKills > 0 ? RunSummary.SystemicNoteFor(sweep.SystemicHardKills) : null));
            RunReporter.Current?.ReportWritten(hf);
        }
        // A detached run also keeps every mutant in a form its queries read: handle, change, verdict, tests.
        if (RunReporter.Current is { } reporter)
        {
            reporter.WriteResults(RunResults.From(outcome, ctx.KeyCatalog ?? outcome.Catalog,
                Directory.GetCurrentDirectory(), reportedCoverage ??= ctx.ReportedCoverage(),
                ctx.Baselines ?? new Dictionary<string, double>(), ctx.Tests ?? ReportTests.None,
                TrustNotesOf(), ctx.TargetOf, ctx.TargetFileName, sweep.TimeoutKilled + sweep.CrashKilled,
                ctx.Aborted, divergent: ctx.Audit?.Divergences.Select(d => d.Mutant.Id).ToList()));
        }
        // Every warm run stuck with no test running, so nothing here is a result: 1, as an empty baseline exits.
        return sweep.SystemicHardKills > 0 && !ctx.Aborted
            ? ExitCodes.NoResult
            : ExitCodes.ForReport(outcome, ctx.Aborted, plan.ThresholdBreak);

        IReadOnlyList<string> TrustNotesOf() => TrustNotes.For(ctx.Audit, trustScan, ctx.Recovery,
            ctx.Sweep.Recycles.Plus(ctx.AuditRecycles), ctx.Binds, ctx.Reuse, outcome.FirstTouchLeftWarm, ctx.Linked,
            // Contained only when one suite failed its second pass, as the summary row says.
            leakSpreads: failing.Count > 1, systemicHardKills: sweep.SystemicHardKills, alone: sweep.Alone);
    }

    private static void WriteArtifact(string path, string content)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(path, content);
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
        Console.Error.WriteLine($"  server-mode probe: {ServerModeProbe.Summarize(result)}");
        Console.Error.WriteLine("  " + (result, refusal) switch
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
        Console.WriteLine($"  --since {plan.Since}: {why} since merge-base {mergeBase} — nothing to mutate{hint}.");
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
            Console.WriteLine($"  Stryker JSON: {jf}");
        }

        return 0;
    }
}
