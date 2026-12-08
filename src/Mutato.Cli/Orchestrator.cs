using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Mutato;

namespace Mutato.Cli;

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
            if (ResolvePlan(opts) is not { } plan)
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
            // Every temp file the run made, on every way out (#806); its workers have all been disposed by now.
            RunTemp.End();
        }
    }

    /// <summary>The window's title: the targets, and the suites run against them.</summary>
    private static string GuiTitle(RunPlan plan)
    {
        var targets = DisplayName(plan.Projects.Select(Path.GetFileNameWithoutExtension).ToList()!);
        var suites = plan.TestsProjects is { Count: > 0 } several
            ? several.Select(Path.GetFileNameWithoutExtension).ToList()
            : [Path.GetFileNameWithoutExtension(plan.TestsProject ?? plan.Tests ?? "")];
        return suites is [""] ? targets : $"{targets} ← {DisplayName(suites!)}";
    }

    /// <summary>What the run mutates, in words: the --filter / --files / --since scope, or "all types".</summary>
    private static string ScopeLabel(RunPlan plan)
    {
        var scopeLabel = (plan.Filter, plan.Files) switch
        {
            ({ } f, { } g) => $"{f} in {g}",
            ({ } f, null) => f,
            (null, { } g) => g,
            _ => "all types",
        };
        if (plan.Since is { } sinceRef)
        {
            scopeLabel = plan.Filter is null && plan.Files is null
                ? $"changed since {sinceRef}"
                : $"{scopeLabel}, changed since {sinceRef}";
        }

        return scopeLabel;
    }

    private static SetupIdentity Identity(RunPlan plan, string target, string targetTf, string tests, string testsTf) =>
        new(target, targetTf, tests, testsTf, ScopeLabel(plan), plan.Workers, plan.ColdSlots, plan.HistoryPath is not null,
            plan.Reuse);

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
        var suitePlans = SuitePlans(plan);
        // A run of several suites discovery found leaves out one that doesn't build or that no host can run, and scores
        // the rest (#765): each suite's host is settled right after its build, so one left out never reaches the join.
        // A suite the user named stops the run, as it always did.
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
                    built = BuildAndInstrument(suitePlans[k], k);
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
            if (Remaining(plan.Projects, plan.TestsProjects!, plan.Reaches!, left.Keys.ToHashSet(), plan.TargetsFound,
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
            plan = Keeping(plan, kept);
            suitePlans = SuitePlans(plan);
        }
        if (SuitesBuildProblem(suitePlans, builds) is { } mismatch)
        {
            buildPhase?.Stop();
            gui?.Phase("build", "failed");
            SetupLog.Refuse(mismatch);
            return 1;
        }
        if (JoinBuilds(plan.Projects, builds) is not { } build)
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
        var displayName = DisplayName(targets.Select(t => t.TargetFileName).ToList());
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
        // A build that left nothing to mutate stops here, before the baseline (#822): ImTools, all of whose source
        // carries an <auto-generated> header, went on to a full coverage pass for nothing. --baseline-only still runs:
        // its point is the suite green-check, not the mutants.
        if (catalog.Count == 0 && !plan.BaselineOnly)
        {
            return NothingToMutate(plan,
                NothingToMutateWhy(GeneratedInScope(GeneratedSkips(builds), plan.Files, null), ScopeLabel(plan)));
        }

        // The second unmutated pass's memory (#549) keys on every file beside a suite's tests, so it is read before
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
    /// the run history (ADR 0002). A run with one suite is the run as it always was.</summary>
    private static async Task<int> ScoreAsync(RunPlan plan, Activity? run, AbortSignal abort, Stopwatch sw,
        IReadOnlyList<SuiteRun> suites, IReadOnlyList<Mutant> catalog, IReadOnlyList<Mutant> keyCatalog,
        IReadOnlyList<BuiltTarget> targets, string displayName, InstrumentationRecovery? recovery, TimeSpan tBuild,
        Action<BaselineDigest>? onBaseline)
    {
        var several = suites.Count > 1;
        // Presentation boundary (E31): plain lines when piped/--plain, an inline live
        // dashboard on an interactive terminal. Build/instrument output above stayed
        // plain on purpose — it scrolls; the live region spans baseline → sweep.
        await using var ui = RunUi.Create(plan.Plain);
        ui.AbortRequested = abort.RequestAbort;
        abort.Token.Register(
            () => ui.Note($"  aborting ({abort.Why}) — finishing in-flight mutants; press again to kill"));
        var scopeLabel = ScopeLabel(plan);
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
        // as its class) would otherwise do without a word (#647).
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

        // The run history (#501), read before the baseline: the second unmutated pass can take its answer from it
        // (#549).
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
                historyKeys!.ToDictionary(kv => kv.Value, kv => TargetIndexOf(targets, kv.Key)))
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
        // A green baseline that reached no mutant in any target (#821) must not score: every mutant would be NoCoverage,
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

        // The re-checked slice against what the history said of it (#502): each disagreement is a reuse that would have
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
                // A type-init warm-first kill isn't read twice (#825), so with the clean replay off nothing vouches for it.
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
            TargetOf: targets.Count > 1 ? m => targets[TargetIndexOf(targets, m.Id)].TargetFileName : null,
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
            // Each suite's tests by name (#646), with every test its verdicts name, reused ones included.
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
        // #820: a run whose warm runs all stuck with no test running observed nothing, and its hard kills would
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
                var owned = catalog.Where(m => TargetIndexOf(targets, m.Id) == k).Select(m => m.Id).ToHashSet();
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
        var byTarget = targets.Select((t, k) => MutantKeys.For(catalog.Where(m => TargetIndexOf(targets, m.Id) == k),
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
            var mine = outcome.Catalog.Where(m => TargetIndexOf(targets, m.Id) == k).ToList();
            var o = RunOutcome.From(mine, outcome.Verdicts, outcome.FirstTouchLeftWarm);
            ui.Report($"  target    {targets[k].TargetFileName.PadRight(width)}  {o.Scored} mutants · {o.Killed} killed · "
                + $"{o.Survived} survived · {o.NoCoverage} no-cover"
                + (o.Unverified > 0 ? $" · {o.Unverified} unverified" : "")
                + (o.Pending > 0 ? $" · {o.Pending} pending" : "")
                // A run that gives no score (#820) gives none per target either.
                + (scored && o.Killed + o.Survived + o.NoCoverage > 0 ? $" · {o.Score:F1}%" : ""));
        }
    }

    /// <summary>How many fresh-worker starts a cold run has to cost before a known killer is tried alone (#501).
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

    /// <summary>Hashes every covering test's code once (#502), so a reused verdict dies with an edit to a test and not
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

    /// <summary>What reuse did this run (#502): the verdicts it took from the history, and the ones whose turn it was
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

    /// <summary>What this run's second unmutated pass tells the history (#549), or null when it has nothing to say: no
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

    /// <summary>What a warm hard-kill is measured against (#612), by which limit ended it (<paramref name="exitCode"/>
    /// null while the worker still runs). A worker that exited <see cref="WarmHostLoop.OverstayExitCode"/> ended itself
    /// when a test overstayed its own budget: <paramref name="overstay"/>, the least any covering test's budget leaves
    /// over its baseline. One killed from outside (<see cref="KilledFromOutside"/>) says nothing, since a busy machine
    /// does that too: a memory cap kills the largest process. Any other exit is a crash the mutant caused (a stack
    /// overflow aborts; Parlot's run 1 had 176 of them), which no budget inferred and no load fakes: the most there is.
    /// A worker still running when it ran out its whole budget is measured by that budget against the covering tests'
    /// prediction; one that went silent past the inactivity window before that, by the window against the slowest
    /// covering test, the most it has to cover. Always the limit, never the time a reading took past it: grace and
    /// unwinding are no evidence. 0 whenever the time is unknown.</summary>
    internal static int HardKillOverrun(int? exitCode, bool prg, long runMs, int budgetMs, int inactivityMs,
        long expectedMs, double? slowestMs, int? overstay)
    {
        if (exitCode is { } code)
        {
            return code == WarmHostLoop.OverstayExitCode ? overstay ?? 0
                : KilledFromOutside(code) ? 0
                    : HistoryEntry.MaxOverrun;
        }

        if (runMs >= budgetMs)
        {
            return RunHistory.Overrun(budgetMs, expectedMs);
        }

        return prg && runMs >= inactivityMs && slowestMs is { } slowest
            ? RunHistory.Overrun(inactivityMs, Math.Max(1, (long)Math.Round(slowest)))
            : 0;
    }

    /// <summary>Why a --timeout (flag or config) can't run, or null when it can: a ceiling below the least budget a mutant
    /// gets leaves the scheduler no budget at all, and used to stop the run after its baseline (#857 review).</summary>
    internal static string? TimeoutRefusal(int? timeoutSec) => timeoutSec < SweepBudget.MinTimeoutSec
        ? $"timeout must be at least {SweepBudget.MinTimeoutSec} seconds (the least budget a mutant gets is 1.5 s), got {timeoutSec}"
        : null;

    /// <summary>Which of a warm hard-kill's causes ended it, for its status reason (#857), read from what
    /// <see cref="HardKillOverrun"/> reads: an exit code means the worker ended, by its own crash (named by its signal on
    /// Unix), by a kill from outside, or by itself on a test that overstayed its own budget; a worker still running ran
    /// out its whole budget, went silent past the inactivity window (in a test, or with none running), or closed its
    /// output before either.</summary>
    internal static string HardKillCause(int? exitCode, bool prg, bool endedIdle, long runMs, int budgetMs,
        int inactivityMs, int graceMs)
    {
        if (exitCode is { } code)
        {
            return code == WarmHostLoop.OverstayExitCode
                ? $"a test overstayed its own budget, and the worker ended itself (exit code {code})"
                : code == int.MinValue
                    ? "the worker exited, with an exit code that can't be read"
                    : KilledFromOutside(code)
                        ? $"the worker was killed from outside ({ExitText(code)})"
                        + (code == 128 + 9 && !OperatingSystem.IsWindows() ? ", as a memory cap does" : "")
                        : $"the worker crashed ({ExitText(code)})";
        }

        return prg && endedIdle
            ? "the worker went silent with no test running (in the suite's set-up or teardown)"
            : runMs >= budgetMs
                ? $"the worker overran its {budgetMs} ms budget + {graceMs} ms grace"
                : prg && runMs >= inactivityMs
                    ? $"the worker went silent past its {inactivityMs} ms inactivity window"
                    : "the worker closed its output before any limit ran out, and hadn't exited yet";

        static string ExitText(int code) =>
            !OperatingSystem.IsWindows() && code is > 128 and < 160
            && SignalName(code - 128, OperatingSystem.IsMacOS()) is { } signal
                ? $"{signal}, exit code {code}"
                : code < 0
                    ? $"exit code 0x{code:X8}"
                    : $"exit code {code}";
    }

    /// <summary>A Unix signal's name by its number, which Linux and macOS agree on except for 7 and 10.</summary>
    internal static string? SignalName(int signal, bool macOS) => signal switch
    {
        1 => "SIGHUP",
        2 => "SIGINT",
        4 => "SIGILL",
        6 => "SIGABRT",
        7 => macOS ? "SIGEMT" : "SIGBUS",
        8 => "SIGFPE",
        9 => "SIGKILL",
        10 => macOS ? "SIGBUS" : "SIGUSR1",
        11 => "SIGSEGV",
        15 => "SIGTERM",
        _ => null,
    };

    /// <summary>Whether a worker's exit code says something outside it ended it: a signal another process sends
    /// (SIGKILL, as a memory cap does, SIGTERM, SIGINT, SIGHUP: 128 + the signal on Unix), a kill on Windows (-1), or a
    /// code that couldn't be read.</summary>
    internal static bool KilledFromOutside(int exitCode) =>
        exitCode is 128 + 9 or 128 + 15 or 128 + 2 or 128 + 1 or -1 or int.MinValue;

    /// <summary>What a warm cooperative timeout is measured against (#612). One answered before its whole budget was
    /// cancelled by a test overstaying its own budget: <paramref name="overstay"/>
    /// (<see cref="SweepBudget.TryOverstayOverrun"/>). One answered after may have been either, an overstay that took
    /// that long to unwind or the budget itself, so it gets the lesser of the two limits. 0 when unknown.</summary>
    internal static int TimeoutOverrun(long runMs, int budgetMs, long expectedMs, int? overstay) =>
        runMs >= budgetMs
            ? Math.Min(RunHistory.Overrun(budgetMs, expectedMs), overstay ?? 0)
            : overstay ?? 0;

    /// <summary>How long a hard-killed worker is given to show it exited (<see cref="HardKillOverrun"/>).</summary>
    private const int CrashExitWaitMs = 100;

    /// <summary>What this run observed of each mutant, for the history (see <see cref="SaveHistory"/>). A reused verdict
    /// wasn't observed, so its record carries over as it was. <paramref name="firstTouchOf"/> gives the first-touch mark
    /// of a mutant this run's pass or an earlier run's found first-touch only (#611). A mutant in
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
                // cause it, so a later run must neither reuse it nor skip its replay (#568).
                // A first-touch read's kill rests on its file's tests, outside its covering key: it keeps no test either (#701).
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
                // Decided with the unreached recheck (#569) or the first-touch read (#701) off, where it would have been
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
    /// look at the mutant tells. A first run's false kills from a worker's leftovers show up here on the second (#568).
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
        // Its lanes share the memory with the cold runs still going, as the sweep's did (#609).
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

    /// <summary>The kills taken as read whose failure turned out suspect (<see cref="SharedFailures{T}"/>, #647), each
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

    /// <summary>The timeout kills the scoring sweep held back as no verdict (<see cref="AloneRescore"/>, #858, #854),
    /// each read again on one lane now that every lane and cold run is done, which decides it. Not when every warm run
    /// of the sweep was stuck in the suite's set-up (#820): that run gives no score, and reading each again alone would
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
        // scoring sweep does: unscored until a cold run has replayed what ran outside a test (#387).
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
        // A cold run decided these, so the reports don't mark them first touch (#567).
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
    /// at once, and their tests run one worker at a time: on NodaTime, starting each in turn was nearly all of a
    /// 16-minute pass (#772). <paramref name="eta"/> counts the pass.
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

        // A warm-first mutant's survival was a cold run's verdict, which replayed what runs outside any test (#387).
        // Its named tests don't cover that, so it rechecks as a cold mutant does.
        bool OutsideTests(Mutant m) => coverage.Map[m.Id].Contains(CoverageMap.Sentinel);

        // So does a mutant a fresh read sent on to a cold full-suite run (#611, #683): its survival is that run's.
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

    /// <summary>Everything a run needs, resolved once up front: CLI flags merged over
    /// config-file values (CLI always wins), paths canonicalized, defaults applied.
    /// Host is null when unset or "auto" — the worker then auto-detects.</summary>
    /// <param name="Project">The first of <see cref="Projects"/>: the run's only target, or the one whose directory
    /// anchors what needs one place (the build's working directory, --since).</param>
    /// <param name="Projects">The run's targets, sorted by path, so their order and ids don't move between runs
    /// (ADR 0002).</param>
    /// <param name="HistoryPaths">Each target's run history file, beside <see cref="Projects"/>; null under
    /// --no-history.</param>
    /// <param name="TestsProject">The suite this plan builds and runs: the run's only one, or, in a suite's own plan
    /// (<see cref="SuiteRun.Plan"/>), that suite.</param>
    /// <param name="TestsProjects">The run's suites in config order, the order they are scored in (ADR 0002); null on
    /// the two-step path (--tests).</param>
    /// <param name="Reaches">With several suites, the targets each of <see cref="TestsProjects"/> reaches, in the run's
    /// order (<see cref="Reach"/>); null with one, which tests every target.</param>
    /// <param name="SuiteTargets">In a suite's own plan, the targets its build instruments: those it reaches. Null for
    /// every one of <see cref="Projects"/>.</param>
    private sealed record RunPlan(
        MutationConfig Config,
        BuildTooling Bt,
        string Project,
        IReadOnlyList<string> Projects,
        IReadOnlyList<string>? HistoryPaths,
        string? Tests,
        string? TestsProject,
        IReadOnlyList<string>? TestsProjects,
        IReadOnlyList<IReadOnlyList<string>>? Reaches,
        IReadOnlyList<string>? SuiteTargets,
        string? Tf,
        string? Filter,
        string? Files,
        string? Since,
        GitScope? SinceScope,
        /// <summary>The test classes the run uses (#548); null for all of them.</summary>
        TestSelection? Selection,
        string? Host,
        int Workers,
        /// <summary>-w or the config key set <see cref="Workers"/>, so the lane count isn't sized from the suite.</summary>
        bool WorkersSet,
        int ColdSlots,
        int TimeoutSec,
        int AuditPercent,
        RecheckMode Recheck,
        bool NumericLiterals,
        bool DataDetail,
        /// <summary>The gated operators that are ON (#191). One field for the whole set
        /// rather than one per row: the CLI spells them separately, they travel together
        /// (one MUTATO_GATED CSV on the wire), and the sixth row costs a table entry
        /// instead of a plumbing pass.</summary>
        IReadOnlySet<GatedOperator> Gated,
        bool IncludeGenerated,
        bool Plain,
        bool BaselineOnly,
        string? Json,
        string? Html,
        bool NoHtml,
        /// <summary>The CI gate (#394): --threshold-break, else thresholds.break. Null = no gate.</summary>
        int? ThresholdBreak,
        /// <summary>The first target's run history file (#501), or null under --no-history.</summary>
        string? HistoryPath,
        /// <summary>Take survivors from the history when their code and covering tests are unchanged (#502).</summary>
        bool Reuse,
        /// <summary>Weave the await guard (#540): on unless --no-await-guard or config await-guard: false.</summary>
        bool AwaitGuard,
        /// <summary>Precompile the suite before the run (<see cref="Cli.Precompile"/>): on unless --no-precompile or
        /// config precompile: false, and never in a folder mutato didn't build into (--tests, --shared-output).</summary>
        bool Precompile,
        /// <summary>Compile the instrumented C# projects with /optimize+ (<see cref="InstrumentationRequest.Optimize"/>):
        /// on unless --no-optimize or config optimize: false. It is part of each C# target's history setup.</summary>
        bool Optimize,
        /// <summary>Discovery found the suites; the user named none (#765). A run of several leaves out one that doesn't
        /// build or that no host can run, where a named one stops the run.</summary>
        bool SuitesFound = false,
        /// <summary>Discovery found the targets too, so one left with no suite is left out with it.</summary>
        bool TargetsFound = false,
        /// <summary>With several suites, the TFM each builds for where it lists it: the newest they all list (#823), so
        /// they load one build of each target. Null: each builds for its own newest.</summary>
        string? TestsTf = null)
    {
        /// <summary>The instrumentation payload for the target — the ONE place it is
        /// assembled (arch #2). BuildTooling.CreateCache and ToEnvironment consume the same
        /// object, so the env block and the cache stamp cannot diverge. CatalogPath starts
        /// empty and is filled in from the instrument cache by the build path.</summary>
        public InstrumentationRequest Request(string onlyAssembly, string onlyTargetFramework = "") => new()
        {
            CatalogPath = "",
            OnlyAssembly = onlyAssembly,
            OnlyTargetFramework = onlyTargetFramework,
            TypeFilter = Filter,
            FileGlobs = Files,
            SinceFiles = SinceScope?.ChangedFiles,
            NumericLiterals = NumericLiterals,
            DataDetail = DataDetail,
            Gated = Gated,
            IncludeGenerated = IncludeGenerated,
            IgnoreMethods = Config.IgnoreMethods ?? [],
            AwaitGuard = AwaitGuard,
            Optimize = Optimize,
        };
    }

    // A config list as the comma-joined value its flag takes (--files, --test-class).
    private static string? Joined(string[]? values) => values is { Length: > 0 } ? string.Join(',', values) : null;

    private static RunPlan? ResolvePlan(MutateOptions opts)
    {
        // --timeout default: the warm-phase per-mutant budget ceiling, in seconds.
        const int DefaultTimeoutSec = 10;

        // Config: .mutato/config.json, or --config <file>. CLI flags override it.
        var cwd = Directory.GetCurrentDirectory();
        SetupLog.Configure(RunUi.IsPlain(opts.Plain));
        var config = MutationConfig.Load(opts.Config, cwd, out var configPath);
        if (configPath is not null)
        {
            SetupLog.Fact(SetupFact.Config, $"  config: {Path.GetRelativePath(cwd, configPath)}",
                Path.GetRelativePath(cwd, configPath));
        }

        // A gate outside 0–100 can never pass (or never fail): refuse it before building
        // anything rather than fail a CI run an hour later for a typo.
        var thresholdBreak = opts.ThresholdBreak ?? config.Thresholds?.Break;
        if (thresholdBreak is < 0 or > 100)
        {
            SetupLog.Refuse($"threshold break must be a percentage between 0 and 100, got {thresholdBreak}");
            return null;
        }

        if (TimeoutRefusal(opts.Timeout ?? config.Timeout) is { } timeoutRefusal)
        {
            SetupLog.Refuse(timeoutRefusal);
            return null;
        }

        // A flag replaces the config's list, as a flag replaces any config value (ADR 0002).
        var projects = opts.Project ?? config.Projects;
        var project = projects?.FirstOrDefault();
        var tests = opts.Tests ?? config.TestAssembly;
        // The suites, in the order given: they are scored in it (ADR 0002). A flag replaces the config's list.
        IReadOnlyList<string>? testsProjects = opts.TestProject ?? config.TestProjects;
        var testsProject = testsProjects?.FirstOrDefault();
        bool suitesFound = false, targetsFound = false;
        // Said once the run settles its suites: one it leaves out before building has no place in the command to pin.
        ProjectPicker.Selection? pinned = null;

        // Zero-config first run: nothing specified anywhere → discover a target/test pair, or, where none stands out,
        // take what `mutato init --yes` would set up and say how to pin it (#647).
        if (project is null && tests is null && testsProject is null)
        {
            if (ProjectPicker.ForRun(cwd, Console.Error) is { } picked)
            {
                projects = [.. picked.Targets];
                project = projects[0];
                testsProjects = picked.Suites;
                testsProject = testsProjects[0];
                suitesFound = targetsFound = true;

                string Rel(IEnumerable<string> paths) => string.Join(
                    ", ",
                    paths.Select(p => Path.GetRelativePath(cwd, p)));

                SetupLog.Fact(SetupFact.Discovered,
                    $"  discovered: {Rel(projects)}  (tests: {Rel(testsProjects)})",
                    projects.Length == 1 && testsProjects.Count == 1
                        ? "target and tests discovered"
                        : $"{projects.Length} target(s) and {testsProjects.Count} test project(s) discovered");
                pinned = picked;
            }
        }
        // --test-project alone (e.g. the hooks package's /t:Mutate target): the target is
        // the test project's single non-test ProjectReference. Several suites each derive theirs (ADR 0002).
        else if (project is null && testsProject is not null
            && DerivedTargets(testsProjects!) is { } derived)
        {
            projects = [.. derived];
            project = derived[0];
            var from = string.Join(", ", testsProjects!.Select(Path.GetFileName));
            var found = string.Join(", ", derived.Select(t => Path.GetRelativePath(cwd, t)));
            SetupLog.Fact(SetupFact.Discovered,
                $"  target{(derived.Count > 1 ? "s" : "")}: {found} (from {from})",
                $"target{(derived.Count > 1 ? "s" : "")} found from {from}");
        }
        // Targets but no suites: every suite that reaches one of them and is named for one of them or references one
        // directly (ADR 0002), found in the checkout that holds the first.
        else if (project is not null && tests is null && testsProject is null)
        {
            var wanted = projects!.Select(PathCanon.Full).ToList();
            var root = HistoryStore.CheckoutRoot(Path.GetDirectoryName(wanted[0])!) ?? cwd;
            var found = ProjectDiscovery.SuitesFor(wanted, root);
            if (found.Count == 0)
            {
                SetupLog.Refuse($"no test project found for {string.Join(", ", wanted.Select(Path.GetFileName))}: none "
                    + $"under {root} reaches one and is named for it or references it directly. Pass --test-project");
                return null;
            }
            testsProjects = found;
            testsProject = found[0];
            suitesFound = true;
            var names = string.Join(", ", found.Select(Path.GetFileName));
            SetupLog.Fact(SetupFact.Discovered,
                $"  tests: {string.Join(", ", found.Select(t => Path.GetRelativePath(cwd, t)))} (found for "
                + $"{string.Join(", ", wanted.Select(Path.GetFileName))})",
                $"tests found: {names}");
        }

        if (project is null || (tests is null && testsProject is null))
        {
            SetupLog.Refuse(
                "no project/tests resolved — pass --project with --test-assembly/--test-project, add a "
              + ".mutato/config.json, or run `mutato init`. See `mutato --help`.");
            return null;
        }

        // Canonical (symlink-resolved) paths only from here down — see PathCanon.Full. Sorted by path, so a target's
        // place in the run, and with it its id base, doesn't move between runs of the same set (ADR 0002).
        var targets = projects!
            .Select(PathCanon.Full)
            .Distinct(PathCanon.Comparer)
            .Order(StringComparer.Ordinal)
            .ToList();
        foreach (var t in targets.Where(t => !File.Exists(t)))
        {
            SetupLog.Refuse($"project not found: {t}");
            return null;
        }
        project = targets[0];
        // Before BuildTooling, which writes into the first target's obj/mutato: nothing is touched for a run refused here.
        var suites = testsProjects?.Select(PathCanon.Full).Distinct(PathCanon.Comparer).ToList();
        if (((suites is { Count: > 1 } ? SeveralSuitesProblem(tests) : null)
                ?? (targets.Count > 1 ? SeveralTargetsProblem(tests, suites) : null)) is { } flagsProblem)
        {
            SetupLog.Refuse(flagsProblem);
            return null;
        }
        // A suite on an adapter that runs its tests out of process (#821) is refused by name before the build. One of
        // several suites discovery found is left out after its build instead, by its host gate, as any it can't run.
        if (!(suitesFound && suites is { Count: > 1 }))
        {
            foreach (var suite in suites ?? [])
            {
                if (ProjectDiscovery.OutOfProcessAdapter(suite) is { } adapter)
                {
                    SetupLog.Refuse(
                        string.Join(Environment.NewLine, TestHostRegistry.OutOfProcessRefusal(adapter, suite)));
                    return null;
                }
            }
        }
        // Which targets each suite tests (ADR 0002): those it reaches. A run's only pair is taken as given.
        IReadOnlyList<IReadOnlyList<string>>? reaches = null;
        if (suites is not null && (targets.Count > 1 || suites.Count > 1))
        {
            reaches = Reach(targets, suites);
            if (ReachProblem(targets, suites, reaches) is { } reachProblem)
            {
                SetupLog.Refuse(reachProblem);
                return null;
            }
        }
        if (targets.Count > 1
            && SharedHistoryProblem(targets, opts.NoHistory ? null : opts.History ?? config.History) is { } problem)
        {
            SetupLog.Refuse(problem);
            return null;
        }
        bool numericLiterals = opts.NumericLiterals || config.HasOperator(MutationConfig.NumericLiteralsOperator);
        bool dataDetail = opts.DataDetail || (config.DataDetail ?? false);
        IReadOnlySet<GatedOperator> gated = GatedOperators.All
            .Where(op => opts.Gated.Contains(op) || config.HasOperator(GatedOperators.Name(op)))
            .ToHashSet();
        bool includeGenerated = opts.IncludeGenerated || (config.IncludeGenerated ?? false);
        bool sharedOutput = opts.SharedOutput;
        if (sharedOutput)
        {
            // Say it out loud. The whole hazard of in-place emission is that it is INVISIBLE
            // afterwards — the mutated assembly is a valid build output that no later command
            // can distinguish, so the one moment we can warn is now.
            SetupLog.Urgent("  ! --shared-output: mutants will be written to this project's real obj/bin. "
                            + "They survive a later `dotnet build` (nothing marks them as stale) and a Debug "
                            + "pack/publish will ship them — rebuild or clean before packaging.");
        }
        var configuration = BuildTooling.ResolveConfiguration(opts.Configuration, config.Configuration);
        if (configuration != BuildTooling.DefaultConfiguration)
        {
            // Named only when it moved off the default: the same suite can be green in one
            // configuration and red in the other, so the output has to say which one ran.
            SetupLog.Fact(SetupFact.Configuration, $"  configuration: {configuration}", configuration);
        }
        var bt = new BuildTooling(
            Path.GetDirectoryName(project)!,
            opts.Wrapper,
            RunUi.IsPlain(opts.Plain),
            sharedOutput,
            configuration);
        if (testsProject is not null)
        {
            testsProject = PathCanon.Full(testsProject);
            if (!File.Exists(testsProject))
            {
                SetupLog.Refuse($"tests project not found: {testsProject}");
                return null;
            }
        }

        // Several suites build for the TFM they share; found ones that can't run with the rest are left out before any
        // of them builds (#823).
        string? testsTf = null;
        if (suites is { Count: > 1 } && tests is null)
        {
            if (SettleSuiteFrameworks(
                    bt,
                    targets,
                    suites,
                    reaches!,
                    suitesFound,
                    targetsFound,
                    out var settleProblem) is not
                { } settled)
            {
                SetupLog.Refuse(settleProblem!);
                return null;
            }
            testsTf = settled.TestsTf;
            if (settled.Suites.Count < suites.Count)
            {
                (targets, suites, reaches) = (settled.Targets, settled.Suites, settled.Reaches);
                testsProject = suites[0];
                if (!PathCanon.Comparer.Equals(targets[0], project))
                {
                    // BuildTooling resolves the SDK from the first target's folder, and isolates the build there.
                    project = targets[0];
                    bt = new BuildTooling(
                        Path.GetDirectoryName(project)!,
                        opts.Wrapper,
                        RunUi.IsPlain(opts.Plain),
                        sharedOutput,
                        configuration);
                }
            }
        }
        if (pinned is not null && ProjectPicker.PinNote(cwd, pinned with { Targets = targets, Suites = suites! }) is
            { } pin)
        {
            SetupLog.Line(pin);
        }

        // --since: resolve the git scope up front so a bad ref fails here, before any build.
        var since = opts.Since ?? config.Since;
        GitScope? sinceScope = null;
        if (since is not null)
        {
            sinceScope = GitScope.Compute(since, Path.GetDirectoryName(project)!);
            if (sinceScope is null)
            {
                return null; // GitScope printed the actionable error
            }
        }

        var plan = new RunPlan(
            Config: config,
            Bt: bt,
            Project: project,
            Projects: targets,
            HistoryPaths: opts.NoHistory ? null : targets.Select(t => HistoryPathFor(t, targets.Count,
                opts.History is { } h ? Path.GetFullPath(h) : config.History)).ToList(),
            Tests: tests,
            TestsProject: testsProject,
            TestsProjects: testsProject is null ? null : suites is { Count: > 1 } ? suites : [testsProject],
            Reaches: suites is { Count: > 1 } ? reaches : null,
            SuiteTargets: null,
            Tf: opts.Tf ?? config.TargetFramework,
            Filter: opts.Filter ?? config.Filter,
            Files: opts.Files ?? Joined(config.Files),
            Since: since,
            SinceScope: sinceScope,
            // Each key on its own, CLI over config, so a repo's committed exclusion still applies under a CLI --test-class.
            Selection: TestSelection.From(
                opts.TestClass ?? Joined(config.TestClasses),
                opts.ExcludeTestClass ?? Joined(config.ExcludeTestClasses)),
            // "auto"/unset → let the worker auto-detect the host; an explicit value is passed through, in its
            // canonical spelling (tunit-runner reads as tunit).
            Host: (opts.Host ?? config.Host) is { } hv && hv != "auto" ? TestHostRegistry.Canonical(hv) : null,
            Workers: opts.Workers ?? config.Workers ?? CpuTopology.DefaultWorkers(),
            WorkersSet: (opts.Workers ?? config.Workers) is not null,
            // A worker count someone set also caps cold runs, since it may be protecting memory. Left to
            // the default, ColdAdmission is the brake: a hung run holds a slot without using any CPU, so
            // a slot per lane made Polly's and Kevlar's later cold runs queue behind idle ones.
            ColdSlots: opts.Workers ?? config.Workers ?? Environment.ProcessorCount,
            AuditPercent: Math.Clamp(opts.Audit ?? config.AuditPercent ?? 0, 0, 100),
            // On by default (#170), short of a slow suite (RecheckPolicy): without it, code reached
            // only from a static initializer runs once, unmutated, before any warm mutant is active,
            // and every mutant in it reads as a false survivor.
            Recheck: RecheckPolicy.Mode(opts.Recheck, opts.NoRecheck, config.Recheck),
            TimeoutSec: opts.Timeout ?? config.Timeout ?? DefaultTimeoutSec,
            NumericLiterals: numericLiterals,
            DataDetail: dataDetail,
            Gated: gated,
            IncludeGenerated: includeGenerated,
            Plain: opts.Plain,
            BaselineOnly: opts.BaselineOnly,
            Json: opts.Json ?? config.JsonReport,
            Html: opts.Html ?? config.HtmlReport,
            NoHtml: opts.NoHtml,
            ThresholdBreak: thresholdBreak,
            // In the user's cache by default, shared by every worktree of the clone (HistoryStore).
            HistoryPath: opts.NoHistory ? null
                : HistoryPathFor(project, targets.Count, opts.History is { } h ? Path.GetFullPath(h) : config.History),
            Reuse: !opts.NoReuse && (config.Reuse ?? true),
            AwaitGuard: !opts.NoAwaitGuard && (config.AwaitGuard ?? true),
            Precompile: !opts.NoPrecompile && (config.Precompile ?? true) && tests is null && !sharedOutput,
            Optimize: !opts.NoOptimize && (config.Optimize ?? true),
            SuitesFound: suitesFound,
            TargetsFound: targetsFound,
            TestsTf: testsTf);

        // A set flag the target's front-end cannot act on must say so BEFORE anything
        // builds — the alternative is a run that reports success while the flag silently
        // did nothing (docs/REALWORLD-FANTOMAS.md: --files printed 883 mutants in a file
        // fsc-mutato never read the key for).
        foreach (var target in targets.DistinctBy(InstrumentationRequest.FrontEndFor))
        {
            foreach (var flag in plan.Request(onlyAssembly: "").UnhonouredBy(
                InstrumentationRequest.FrontEndFor(target)))
            {
                SetupLog.Line(
                    $"  ! {flag} is not implemented by {BuildTooling.WrapperNameFor(target)} — the flag will have no effect on "
                    + (targets.Count > 1 ? $"{Path.GetFileName(target)}" : "this run"));
            }
        }

        return plan;
    }

    /// <summary>One plan per suite, in the run's order (ADR 0002), each building the targets it reaches; a run's only
    /// suite runs the run's own.</summary>
    private static List<RunPlan> SuitePlans(RunPlan plan) => plan.TestsProjects is { Count: > 1 } several
        ? several.Select((t, k) => plan with { TestsProject = t, SuiteTargets = plan.Reaches![k] }).ToList()
        : [plan];

    /// <summary>
    /// What a run of several suites keeps when those at <paramref name="left"/> are left out (#765): the other suites,
    /// and the targets they reach, each by its index. Null, with <paramref name="problem"/>, when no suite is left, or
    /// when a target the user named has none left: a target discovery found goes with its suites, a named one doesn't.
    /// <paramref name="reaches"/> is <see cref="Reach"/>'s.
    /// </summary>
    internal static (IReadOnlyList<int> Suites, IReadOnlyList<int> Targets)? Remaining(IReadOnlyList<string> targets,
        IReadOnlyList<string> suites, IReadOnlyList<IReadOnlyList<string>> reaches, IReadOnlySet<int> left,
        bool targetsFound, out string? problem)
    {
        static string Names(IEnumerable<string> paths) => string.Join(", ", paths.Select(Path.GetFileName));

        var kept = Enumerable.Range(0, suites.Count).Where(k => !left.Contains(k)).ToList();
        if (kept.Count == 0)
        {
            problem = $"no test project is left to run: {Names(suites)} {(suites.Count == 1 ? "was" : "were")} left out";
            return null;
        }
        var reached = kept.SelectMany(k => reaches[k]).ToHashSet(PathCanon.Comparer);
        var orphaned = targets.Where(t => !reached.Contains(t)).ToList();
        if (orphaned.Count > 0 && !targetsFound)
        {
            problem = $"{Names(orphaned)} {(orphaned.Count == 1 ? "has" : "have")} no test project left to run: pass "
                + "--test-project for the suites that test it";
            return null;
        }
        problem = null;
        return (kept, Enumerable.Range(0, targets.Count).Where(i => reached.Contains(targets[i])).ToList());
    }

    /// <summary>What a red baseline leaves the user to choose (#856), the last lines of the run's failure: the failing
    /// tests by Class.Method (a test's cases are one name), then the explicit ways on — fix them, leave their classes out
    /// with --exclude-test-class, or, in a run of several suites, name the suites to run without this one. A red suite
    /// always stops the run: on akka.net one timing test in suite 5 of 40 did, and Stu chose that it should, loudly.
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

    /// <summary>A run of several suites before any builds (#823): the TFM they share (<see cref="TfmPolicy.SharedTestsTf"/>),
    /// and, where discovery found them, the run without those that can't run with the rest (<see
    /// cref="TfmPolicy.SettleFound"/>), each said in a line, as a failed build leaves one out (#765). Null, with
    /// <paramref name="problem"/>, when <see cref="Remaining"/> leaves no run.</summary>
    private static (string? TestsTf, List<string> Targets, List<string> Suites, IReadOnlyList<IReadOnlyList<string>> Reaches)? SettleSuiteFrameworks(BuildTooling bt, List<string> targets, List<string> suites,
        IReadOnlyList<IReadOnlyList<string>> reaches, bool suitesFound, bool targetsFound, out string? problem)
    {
        problem = null;
        // One evaluation each, a few at a time: the builds read them again from BuildTooling's memo.
        var tfms = new string[]?[suites.Count];
        Parallel.For(0, suites.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 },
            k => tfms[k] = bt.TryDetectTfms(suites[k]));
        if (!suitesFound)
        {
            return (TfmPolicy.SharedTestsTf([.. tfms.OfType<string[]>()]), targets, suites, reaches);
        }

        // The targets each references itself: one it reaches through another project gets that project's pick.
        var references = new List<IReadOnlyList<string>>();
        for (var k = 0; k < suites.Count; k++)
        {
            var reached = reaches[k];
            references.Add([.. ProjectDiscovery.ProjectRefs(suites[k])
                    .Select(PathCanon.Full)
                    .Where(r => reached.Contains(r, PathCanon.Comparer))]);
        }
        var settled = TfmPolicy.SettleFound(
            suites,
            tfms,
            references,
            bt.TryDetectTfms,
            ProjectDiscovery.PinnedTargetTf);
        if (settled.Left.Count == 0)
        {
            return (settled.Shared, targets, suites, reaches);
        }
        foreach (var (k, why) in settled.Left)
        {
            SetupLog.Line($"  ! {Path.GetFileName(suites[k])} left out: {why}. Discovery found it; a suite named with "
                + "--test-project stops the run instead");
        }
        if (Remaining(targets, suites, reaches, settled.Left.Keys.ToHashSet(), targetsFound, out problem) is not
            { } kept)
        {
            return null;
        }
        if (kept.Targets.Count < targets.Count)
        {
            var gone = targets.Where((_, i) => !kept.Targets.Contains(i)).Select(Path.GetFileName).ToList();
            SetupLog.Line($"  ! {string.Join(", ", gone)} left out with {(settled.Left.Count == 1 ? "it" : "them")}: no "
                + $"other suite reaches {(gone.Count == 1 ? "it" : "them")}");
        }
        return (settled.Shared, [.. kept.Targets.Select(i => targets[i])], [.. kept.Suites.Select(k => suites[k])],
            [.. kept.Suites.Select(k => reaches[k])]);
    }

    /// <summary>Why a run can't go on without the suites at <paramref name="left"/> (#765); null when it can. A suite left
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

    /// <summary>A green baseline whose coverage pass reached no mutant in any target (#821), refused: the run stops with 1.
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

    /// <summary>The run as <see cref="Remaining"/> leaves it: its suites, targets, their history files and reach.</summary>
    private static RunPlan Keeping(RunPlan plan, (IReadOnlyList<int> Suites, IReadOnlyList<int> Targets) kept)
    {
        var suites = kept.Suites.Select(k => plan.TestsProjects![k]).ToList();
        var targets = kept.Targets.Select(i => plan.Projects[i]).ToList();
        var history = plan.HistoryPaths is { } paths ? kept.Targets.Select(i => paths[i]).ToList() : null;
        return plan with
        {
            Project = targets[0],
            Projects = targets,
            HistoryPaths = history,
            HistoryPath = history?[0],
            TestsProject = suites[0],
            TestsProjects = suites,
            Reaches = suites.Count > 1 ? kept.Suites.Select(k => plan.Reaches![k]).ToList() : null,
        };
    }

    /// <summary>The host a found suite of a run of several runs on, settled right after its build (#765), or why none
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

    /// <summary>
    /// Why a run can't take several targets, before anything builds (ADR 0002); null when it can. Each suite builds the
    /// targets it reaches in one pass through the wrapper; a prebuilt --tests stays single-target.
    /// </summary>
    internal static string? SeveralTargetsProblem(string? tests, IReadOnlyList<string>? testsProjects) =>
        testsProjects is not { Count: > 0 } || tests is not null
            ? "several targets are built in one pass through --test-project; --test-assembly takes one target"
            : null;

    /// <summary>
    /// Why a run can't take these several suites, before anything builds (ADR 0002); null when it can. Each is built
    /// through the wrapper: a prebuilt --tests stays single-suite.
    /// </summary>
    internal static string? SeveralSuitesProblem(string? tests) =>
        tests is not null
            ? "several test projects are built one after another through --test-project; --test-assembly takes one"
            : null;

    /// <summary>The targets each suite reaches (ADR 0002): those of <paramref name="targets"/> in its
    /// <c>ProjectReference</c> closure, read from the project files, in the run's order. A suite tests every target it
    /// reaches, and only those.</summary>
    internal static IReadOnlyList<IReadOnlyList<string>> Reach(IReadOnlyList<string> targets,
        IReadOnlyList<string> suites) =>
        suites.Select(s => ProjectDiscovery.ReferenceClosure([s]).Select(PathCanon.Full).ToHashSet(PathCanon.Comparer))
            .Select(closure => (IReadOnlyList<string>)targets.Where(closure.Contains).ToList())
            .ToList();

    /// <summary>Why the suites can't test these targets, before anything builds (ADR 0002); null when they can. A target
    /// no suite reaches would never be loaded, so every mutant in it would score no coverage, and a suite that reaches no
    /// target has nothing to test. <paramref name="reach"/> is <see cref="Reach"/>'s.</summary>
    internal static string? ReachProblem(IReadOnlyList<string> targets, IReadOnlyList<string> suites,
        IReadOnlyList<IReadOnlyList<string>> reach)
    {
        if (suites.FirstOrDefault(s => !File.Exists(s)) is { } missing)
        {
            return $"tests project not found: {missing}";
        }

        static string Names(IEnumerable<string> paths) => string.Join(", ", paths.Select(Path.GetFileName));

        var reached = reach.SelectMany(r => r).ToHashSet(PathCanon.Comparer);
        if (targets.Where(t => !reached.Contains(t)).ToList() is { Count: > 0 } unreached)
        {
            return (suites.Count == 1
                ? $"{Path.GetFileName(suites[0])} doesn't reference {Names(unreached)}"
                : $"none of {Names(suites)} references {Names(unreached)}")
                + ", directly or through another project: its tests can't load a target it doesn't reach";
        }
        var idle = suites.Where((_, k) => reach[k].Count == 0).ToList();
        return idle.Count == 0
            ? null
            : $"{Names(idle)} {(idle.Count == 1 ? "doesn't" : "don't")} reference "
                + (targets.Count == 1 ? Path.GetFileName(targets[0]) : $"any of {Names(targets)}")
                + ", directly or through another project: a suite can't test a target it doesn't reach";
    }

    /// <summary>The targets the suites name, given none (ADR 0002): each suite's own
    /// (<see cref="ProjectDiscovery.TargetForTests"/>), once each, in the order the suites give them. Null when a suite
    /// derives none, which the run then refuses as having no project.</summary>
    private static IReadOnlyList<string>? DerivedTargets(IReadOnlyList<string> testsProjects)
    {
        var derived = testsProjects.Select(t => ProjectDiscovery.TargetForTests(Path.GetFullPath(t))).ToList();
        return derived.Any(d => d is null)
            ? null
            : derived.Select(d => PathCanon.Full(d!)).Distinct(PathCanon.Comparer).ToList();
    }

    /// <summary>Why several targets can't each take a file named after <paramref name="explicitHistory"/> (--history,
    /// or the config's): two of them share a project name, so <see cref="HistoryPathFor"/> would give both one file.
    /// Null when they can, or when the history is in its default place, which is unique per project.</summary>
    internal static string? SharedHistoryProblem(IReadOnlyList<string> targets, string? explicitHistory) =>
        explicitHistory is not null
        && targets.GroupBy(t => Path.GetFileNameWithoutExtension(t), PathCanon.Comparer)
            .FirstOrDefault(g => g.Count() > 1) is { } same
            ? $"two targets are both named {same.Key}, so they'd share one --history file "
                + $"({explicitHistory}.{same.Key}.bin); leave --history out, and each keeps its own in the user's cache"
            : null;

    /// <summary>A target's run history file: <paramref name="explicitPath"/> (--history, or the config's) as it is for
    /// a run's only target, and as <c>&lt;file&gt;.&lt;target&gt;.bin</c> for each of several, since every target keeps
    /// its own (ADR 0002); otherwise the default in the user's cache, shared by every worktree of the clone.</summary>
    internal static string HistoryPathFor(string project, int targetCount, string? explicitPath) =>
        explicitPath is null ? HistoryStore.DefaultPath(project)
            : targetCount == 1 ? explicitPath
                : $"{explicitPath}.{Path.GetFileNameWithoutExtension(project)}.bin";

    /// <summary>One suite's build: the tests it built, and each target it instrumented (ADR 0002).</summary>
    /// <param name="Parts">The targets the build instrumented, in the run's order, each with its own catalog under its
    /// local ids; <see cref="JoinBuilds"/> makes the run's catalog of them.</param>
    private sealed record BuildOutput(string Tests, IReadOnlyList<BuiltPart> Parts);

    /// <summary>One target as a suite's build left it: its project, the file the tests load and where they load it from,
    /// its catalog numbered from 1, what its instrumentation kept of what it collected, and what it skipped as
    /// generated.</summary>
    private sealed record BuiltPart(string Project, string TargetFileName, IReadOnlyList<Mutant> Catalog,
        string Loaded, InstrumentationRecovery? Recovery, GeneratedSkip Generated);

    /// <summary>The run's catalog over every suite's build (ADR 0002).</summary>
    /// <param name="Targets">Each target with its id base and how many mutants it has, in the run's order: target
    /// <c>k</c>'s mutants are the <c>Count</c> ids after its <c>Base</c>.</param>
    /// <param name="SuiteBases">Each suite's id map, by the assembly names of the targets its tests load; null when that
    /// assembly couldn't be read.</param>
    /// <param name="Recovery">What instrumentation kept of what it collected, over every target.</param>
    private sealed record RunBuild(IReadOnlyList<Mutant> Catalog, IReadOnlyList<BuiltTarget> Targets,
        IReadOnlyList<IdBases?> SuiteBases, InstrumentationRecovery? Recovery);

    /// <summary>One target of a run as built: its project, the file the tests load, its id base and its mutant count.
    /// </summary>
    internal sealed record BuiltTarget(string Project, string TargetFileName, int Base, int Count);

    /// <summary>Which of <paramref name="targets"/> (in the run's order) a global mutant id belongs to: the last whose base
    /// is below it, since each target's ids follow the one before's (ADR 0002).</summary>
    internal static int TargetIndexOf(IReadOnlyList<BuiltTarget> targets, int mutantId)
    {
        var k = 0;
        while (k + 1 < targets.Count && targets[k + 1].Base < mutantId)
        {
            k++;
        }
        return k;
    }

    // Build + instrument. Cooperative hooks are the TEST AUTHOR's opt-in: reference
    // the optional Mutato.Testing library and flow MutationTesting.CancellationToken /
    // call MutationTesting.DeclareOperationSize (or MutationTimeGuard.Wrap for
    // TimeProviders) from your own test adapters — inert under a normal test run.
    /// <param name="suite">Which of the run's suites <paramref name="plan"/> builds (ADR 0002): the first draws the
    /// run's identity card, a later one says its build in a line.</param>
    private static BuildOutput? BuildAndInstrument(RunPlan plan, int suite = 0) =>
        plan.TestsProject is not null
            ? BuildSinglePass(plan, suite)
            : BuildTwoStep(plan);

    // SINGLE PASS (--test-project): build the TEST project
    // through csc-mutato. MSBuild flows CscToolPath down to project references, so the
    // wrapper sees the whole graph; MUTATO_ONLY makes it mutate exactly the target's
    // compilation and pass every other one through to the real csc verbatim. One
    // build, the target compiles ONCE (instrumented), and MSBuild's own copy-local
    // step lands it in the test dir — no second build, no dll swap. The target's
    // compile is forced by deleting its obj-level assembly (everything else stays
    // incremental; dependents skip when the deterministic ref assembly is unchanged).
    private static BuildOutput? BuildSinglePass(RunPlan plan, int suite = 0)
    {
        var (bt, testsProject) = (plan.Bt, plan.TestsProject!);
        var testsTfms = bt.DetectTfms(testsProject);
        if (TfmPolicy.FrameworkOnlyTests(testsTfms, Path.GetFileName(testsProject)) is { } frameworkOnly)
        {
            SetupLog.Refuse(frameworkOnly);
            return null;
        }
        var testsTf = plan.TestsTf is { } shared
            && testsTfms.FirstOrDefault(t => t.Equals(shared, StringComparison.OrdinalIgnoreCase)) is { } listed
            ? listed
            : TfmPolicy.Pick(testsTfms, null);
        var tests = bt.GetProp(testsProject, testsTf, "TargetPath"); // resolvable pre-build
        var targets = new List<SinglePassTarget>();
        foreach (var project in plan.SuiteTargets ?? plan.Projects)
        {
            if (SinglePassTarget.Prepare(plan, project, testsProject, testsTfms, testsTf, tests) is not { } target)
            {
                return null;
            }
            targets.Add(target);
        }
        if (targets.GroupBy(t => t.TargetFileName, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1)
            is { } same)
        {
            SetupLog.Refuse($"{string.Join(" and ", same.Select(t => Path.GetFileName(t.Project)))} both build "
                + $"{same.Key}: the build tells its targets apart by file name");
            return null;
        }
        // Only now, once the run is known to go ahead: a refused run leaves every cache and obj assembly as it was.
        foreach (var t in targets)
        {
            t.ForceIfStale();
        }
        ForgetFormerTargets(bt, testsProject, plan.Projects);

        var display = DisplayName(targets.Select(t => t.TargetFileName).ToList());
        var starting = $"  single-pass: building {Path.GetFileName(testsProject)} ({testsTf}) + instrumented "
            + string.Join(", ", targets.Select(t => $"{t.TargetFileName} ({t.Tf})"))
            + $" via {string.Join(" + ", targets.Select(t => BuildTooling.WrapperNameFor(t.Project)).Distinct())} …";
        if (suite == 0)
        {
            // The run's identity card names every target of the run, of which this suite may build only some.
            var runTargets = plan.Projects.Count == targets.Count
                ? display
                : $"{targets[0].TargetFileName} + {plan.Projects.Count - 1}";
            SetupLog.BuildStarting(starting, Identity(plan, runTargets, targets[0].Tf,
                DisplayName((plan.TestsProjects ?? [testsProject]).Select(Path.GetFileName).ToList()!), testsTf));
        }
        else
        {
            // One identity card per run: a later suite's build is a line under it (ADR 0002).
            SetupLog.Line(starting);
        }
        var tsw = Stopwatch.StartNew();
        foreach (var t in targets)
        {
            t.CatalogBefore = File.Exists(t.CatalogPath) ? File.GetLastWriteTimeUtc(t.CatalogPath) : default;
            t.BuildStarted = DateTime.UtcNow;
            TargetCompiles.Reset(t.CatalogPath);
        }
        bt.BuildViaWrapper(testsProject, testsTf, TargetList(targets).ToEnvironment(), noIncremental: false);
        // The assembly the tests load is each target's copy in their output directory; its framework decides which
        // compile the catalog has to come from.
        var testDir = Path.GetDirectoryName(tests)!;
        var compiles = targets.ToDictionary(t => t, t => BuildTooling.TakeCompiles(t.CatalogPath));
        var rebuild = new List<SinglePassTarget>();
        foreach (var t in targets)
        {
            if (TargetCompiles.RebuildFor(compiles[t], RunHistory.TargetFrameworkOf(t.LoadedIn(testDir)),
                    HasCatalog(t.CatalogPath)) is { } built)
            {
                // The filter passed through the compile the tests load: an explicit --tf naming a framework they don't
                // load (#522's shape), or a source edit after such a run, while the reused stamp still names the --tf.
                // Instrument the build the tests load, and let the mismatch line below name it.
                SetupLog.Line(
                    $"  the tests' build compiles {t.TargetFileName} for {built}, not {t.Tf}: instrumenting that build");
                t.Request = t.Request with { OnlyTargetFramework = built };
                ForceTargetCompile(t.ObjDll, t.Tf, t.Tfms);
                rebuild.Add(t);
            }
        }
        if (rebuild.Count > 0)
        {
            bt.BuildViaWrapper(testsProject, testsTf, TargetList(targets).ToEnvironment(), noIncremental: false);
            foreach (var t in rebuild)
            {
                compiles[t] = BuildTooling.TakeCompiles(t.CatalogPath);
            }
        }

        var catalogs = new List<IReadOnlyList<Mutant>>();
        foreach (var t in targets)
        {
            if (t.Finish(compiles[t], testDir, plan.Tf, plan.Bt.RecoverySaid) is not { } catalog)
            {
                return null;
            }
            catalogs.Add(catalog);
        }
        var upToDate = targets.All(t => t.UpToDate);
        var wrappers = string.Join(" + ", targets.Select(t => BuildTooling.WrapperNameFor(t.Project)).Distinct());
        // A target an earlier suite's build compiled is up to date here (ADR 0002): said, since it compiles once a run.
        var reusedTargets = targets.Count > 1 && !upToDate && targets.Any(t => t.UpToDate)
            ? $" ({string.Join(", ", targets.Where(t => t.UpToDate).Select(t => t.TargetFileName))} up to date)"
            : "";
        var builtLine = upToDate
            ? $"  build up-to-date in {tsw.Elapsed.TotalSeconds:F1}s — reused instrumented {display} + mutant catalog -> {Path.GetFileName(tests)}"
            : $"  built + instrumented in {tsw.Elapsed.TotalSeconds:F1}s -> {Path.GetFileName(tests)}{reusedTargets}";
        if (suite > 0)
        {
            // The prepare card's build row is the first suite's; a later suite's build is a line, like its start.
            SetupLog.Line(builtLine);
        }
        else
        {
            SetupLog.Fact(SetupFact.Build, builtLine,
                upToDate
                    ? $"up to date · reused instrumented {RunCards.Esc(display)} and its mutant catalog [{RunCards.Faint}]· {tsw.Elapsed.TotalSeconds:F1}s[/]"
                    : $"built + instrumented {RunCards.Esc(display)} via {wrappers} [{RunCards.Faint}]· {tsw.Elapsed.TotalSeconds:F1}s[/]");
        }
        tests = Path.GetFullPath(tests);
        if (!File.Exists(tests))
        {
            SetupLog.Refuse($"tests not found: {tests}");
            return null;
        }

        return new BuildOutput(tests,
            targets.Select((t, k) => new BuiltPart(t.Project, t.TargetFileName, catalogs[k], t.LoadedIn(testDir),
                t.Recovery, t.Generated)).ToList());
    }

    /// <summary>The run's one catalog from its suites' builds (ADR 0002): each target's catalog from the first build
    /// that has it, its ids moved up by its base, the bases packed end to end in the run's order over every target of
    /// the run; and each suite's id map, naming the targets its tests load. A target's base is the same in every suite.
    /// Null, after saying why, when two targets' assemblies share a name or one can't be read: their ids couldn't be
    /// kept apart.</summary>
    private static RunBuild? JoinBuilds(IReadOnlyList<string> projects, IReadOnlyList<BuildOutput> builds)
    {
        var parts = projects
            .Select(p => builds.SelectMany(b => b.Parts).First(x => PathCanon.Comparer.Equals(x.Project, p)))
            .ToList();
        if (parts.Count == 1)
        {
            // A run's only target owns every id from 1, as before ADR 0002.
            var only = parts[0];
            var single = IdBases.AssemblyNameOf(only.Loaded) is { } assembly ? IdBases.Single(assembly) : null;
            return new RunBuild(only.Catalog, [
                new BuiltTarget(only.Project, only.TargetFileName, 0, only.Catalog.Count)
            ],
                builds.Select(_ => single).ToList(), only.Recovery);
        }

        var names = new List<string>();
        foreach (var part in parts)
        {
            if (IdBases.AssemblyNameOf(part.Loaded) is not { } name)
            {
                SetupLog.Refuse($"could not read the assembly name of {part.Loaded}, which its id base is keyed by");
                return null;
            }
            names.Add(name);
        }
        if (names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } same)
        {
            SetupLog.Refuse($"two targets build an assembly named {same.Key}: the tests could load only one of them");
            return null;
        }

        var bases = IdBases.Assign(
            names.Select((n, k) => (n, parts[k].Catalog.Count == 0 ? 0 : parts[k].Catalog.Max(m => m.Id))));
        var joined = new List<Mutant>();
        var built = new List<BuiltTarget>();
        for (var k = 0; k < parts.Count; k++)
        {
            var idBase = bases.Entries[k].Base;
            joined.AddRange(idBase == 0 ? parts[k].Catalog : parts[k].Catalog.Select(m => m.WithId(m.Id + idBase)));
            built.Add(new BuiltTarget(parts[k].Project, parts[k].TargetFileName, idBase, parts[k].Catalog.Count));
        }
        // Each suite's processes get the bases of the targets they load.
        var suiteBases = builds.Select(b => (IdBases?)bases.Only(b.Parts.Select(
            part => names[parts.FindIndex(x => PathCanon.Comparer.Equals(x.Project, part.Project))]))).ToList();
        return new RunBuild(joined, built, suiteBases,
            InstrumentationRecovery.Combine(parts.Select(p => p.Recovery).ToList()));
    }

    /// <summary>The targets as the run names them: the only one, or the first and how many more.</summary>
    internal static string DisplayName(IReadOnlyList<string> targetFileNames) =>
        targetFileNames.Count == 1 ? targetFileNames[0] : $"{targetFileNames[0]} + {targetFileNames.Count - 1}";

    /// <summary>Why a single-pass build left no catalog for <paramref name="project"/> (no bail, nothing competing): a
    /// build that couldn't route its compile through the wrapper (<paramref name="notWrapped"/>, why) compiled it plain;
    /// a build that compiled it (<paramref name="compiled"/>, its assembly) had the wrapper die before it wrote one, or
    /// say nothing (#853: SageTUI's fsc-mutato ran out of memory), so the line names the <paramref name="catalog"/> it
    /// looked for; a suite that doesn't reference it as a project never compiles it, as a package consumer doesn't
    /// (#824: timewarp-state's packaging suite); one that does had the compile skipped as up to date.</summary>
    internal static string NoCatalogReason(string targetFileName, string project, string testsProject,
        string? compiled = null, string? catalog = null, string? notWrapped = null) =>
        notWrapped is not null
            ? $"single-pass build produced no mutant catalog for {targetFileName} at {catalog}: the build couldn't route "
                + $"its compile through {BuildTooling.WrapperNameFor(project)}, so it compiled plain — {notWrapped}"
            : compiled is not null
                ? $"single-pass build compiled {targetFileName} ({compiled}) but no mutant catalog appeared at {catalog}: "
                    + $"{BuildTooling.WrapperNameFor(project)} failed without saying why. Set MUTATO_LOG=<file> and rerun to "
                    + "keep its log, and please report it"
                : ProjectDiscovery.ReferenceClosure([testsProject], built: true).Contains(Path.GetFullPath(project))
                    ? $"single-pass build produced no mutant catalog for {targetFileName} — the target's compile was skipped "
                        + "as up-to-date (obj assembly not deletable?); rerun or use --test-assembly <dll>"
                    : $"single-pass build produced no mutant catalog for {targetFileName}: {Path.GetFileName(testsProject)} "
                        + $"doesn't reference {Path.GetFileName(project)} as a project, so its build never compiles it (a package "
                        + "reference builds nothing to instrument); pass --test-project for a test project that references it";

    /// <summary>One target of a single-pass build: what its instrument cache and compile need before the build, and the
    /// checks its catalog must pass after it.</summary>
    private sealed class SinglePassTarget
    {
        public required string Project
        {
            get; init;
        }
        public required string TestsProject
        {
            get; init;
        }
        public required string Tf
        {
            get; init;
        }
        public required string[] Tfms
        {
            get; init;
        }
        public required string TargetFileName
        {
            get; init;
        }
        public required string ObjDll
        {
            get; init;
        }
        public required InstrumentCache Cache
        {
            get; init;
        }
        public required InstrumentationRequest Request
        {
            get; set;
        }
        public DateTime CatalogBefore
        {
            get; set;
        }
        /// <summary>When the build that compiles this target began: an obj assembly written since is this build's.</summary>
        public DateTime BuildStarted
        {
            get; set;
        }
        /// <summary>Why the build can't route this target's compile through its wrapper, or null when it can.</summary>
        public string? NotWrapped
        {
            get; init;
        }
        public InstrumentationRecovery? Recovery
        {
            get; private set;
        }
        /// <summary>What the compile skipped as generated (#822), once <see cref="Finish"/> has read it.</summary>
        public GeneratedSkip Generated
        {
            get; private set;
        } = new([], 0);
        public bool UpToDate
        {
            get; private set;
        }

        public string CatalogPath => Cache.CatalogPath;

        public string LoadedIn(string testDir) => Path.Combine(testDir, TargetFileName);

        // Stamp matches (engine + mutation flags unchanged since the persisted catalog was written) -> leave the
        // target's compile to MSBuild's own up-to-date check: an unchanged target skips Csc and this run reuses the
        // instrumented obj assembly and the catalog; a source edit recompiles through the wrapper, which rewrites both.
        // Stamp differs -> force the target's Csc by deleting its obj assembly, as always. Instrument only the compile
        // for tf (#605): the tests' graph can compile the target again for another framework, and that compile would
        // overwrite the catalog. Keyed on the moniker each compile carries.
        public static SinglePassTarget? Prepare(RunPlan plan, string project, string testsProject, string[] testsTfms,
            string testsTf, string tests)
        {
            var bt = plan.Bt;
            var targetTfms = bt.DetectTfms(project);
            var pinned = ProjectDiscovery.PinnedTargetTf(testsProject, project);
            var tf = TfmPolicy.Resolve(targetTfms, plan.Tf, tests, pinned, testsTf);
            if (TfmPolicy.UnsupportedTarget(tf, Path.GetFileName(project)) is { } unsupported)
            {
                SetupLog.Refuse(unsupported);
                return null;
            }
            var props = bt.GetProps(project, tf, "TargetFileName", "IntermediateOutputPath", "MSBuildProjectDirectory",
                "TargetFrameworkMoniker");
            var targetFileName = props[0];
            if (targetFileName.Length == 0)
            {
                SetupLog.Refuse($"could not resolve TargetFileName for {project} ({tf})");
                return null;
            }
            // MSBuild path properties can mix separators (e.g. "obj\Debug/net10.0/") — normalize.
            var objDll = Path.Combine(props[2], props[1].Replace('\\', Path.DirectorySeparatorChar), targetFileName);
            var request = plan.Request(targetFileName, props[3]);
            var cache = bt.CreateCache(project, tf, request, objDll);
            return new SinglePassTarget
            {
                Project = project,
                TestsProject = testsProject,
                Tf = tf,
                Tfms = targetTfms,
                TargetFileName = targetFileName,
                ObjDll = objDll,
                Cache = cache,
                Request = request with { CatalogPath = cache.CatalogPath },
                NotWrapped = bt.NotWrappedWhy(project),
            };
        }

        /// <summary>Before the build, once every target is prepared and none refused: a stale cache is invalidated and the
        /// target's compile forced, in every TFM, since the tests' build compiles the TFM they reference, which needn't
        /// be the one --tf names (#522: after --tf net10.0 runs, --tf net8.0 deleted a net8.0 assembly that never
        /// existed, net10.0 stayed up to date, and no catalog was written).</summary>
        public void ForceIfStale()
        {
            if (Cache.CanReuse)
            {
                return;
            }

            Cache.Invalidate();
            var forced = ForceTargetCompile(ObjDll, Tf, Tfms);
            skipSuspected = forced == 0 && UpToDateSkipPlausible(ObjDll, Tf);
        }

        // Nothing to delete, beside an earlier build's outputs: MSBuild might skip the target's compile. Only the build
        // can say whether it did, so Finish warns, if it didn't compile the target (#772).
        bool skipSuspected;

        /// <summary>The target's catalog once the build is done, or null after saying why it can't be trusted.</summary>
        /// <param name="said">The instrumentation records the run has said (<see cref="BuildTooling.RecoverySaid"/>).
        /// </param>
        public IReadOnlyList<Mutant>? Finish(IReadOnlyList<TargetCompile> compiles, string testDir, string? explicitTf,
            ISet<string> said)
        {
            var catFile = CatalogPath;
            var compiled = compiles.Count > 0 || WrapperRanSince(catFile, CatalogBefore, BuildStarted);
            if (ObjMissingWarning(ObjDll, skipSuspected, compiled) is { } warning)
            {
                SetupLog.Line(warning);
            }
            if (!compiled && ObjAssembliesOfEveryTfm(ObjDll, Tf, Tfms).Any(Cache.CompiledSinceStamp))
            {
                // The target compiled, the wrapper recorded nothing and the catalog wasn't rewritten: it passed the
                // compile through (an unreadable target list), so the assembly is plain and the catalog the stamp vouches
                // for describes the sources before. A rewritten catalog is an instrumented compile: fsc-mutato keeps no
                // compile ledger. Every framework's assembly, not only --tf's: the catalog may describe the one the tests
                // load (#522's fallback).
                SetupLog.Refuse($"{TargetFileName} compiled without being instrumented, so its mutant catalog describes "
                    + "an earlier build; rerun");
                Cache.Invalidate();
                return null;
            }
            if (BuildTooling.SayCompeting(compiles, TargetFileName))
            {
                // The compiles overwrote the catalog a committed stamp may still vouch for: an unchanged next run would
                // reuse it without compiling, and with no ledger to catch it.
                Cache.Invalidate();
                return null;
            }
            Generated = BuildTooling.ReportSkippedSources(catFile, TargetFileName, Cache.Persisted);
            Recovery = BuildTooling.ReportRecovery(catFile, Cache.Persisted, said, (Project, Tf));
            if (Recovery is { Bailed: true } bailed)
            {
                // A bail leaves no catalog, which used to be indistinguishable from a compile
                // MSBuild skipped as up-to-date — the message below, and wrong. The recovery
                // record is what tells the two apart (#238).
                BuildTooling.SayBailed(bailed);
                return null;
            }
            if (!HasCatalog(catFile))
            {
                SetupLog.Refuse(NoCatalogReason(TargetFileName, Project, TestsProject,
                    CompiledSince(ObjDll, BuildStarted), catFile, NotWrapped));
                return null;
            }
            // The last word on #605, reused catalogs included: the catalog must describe the build the tests load.
            var loaded = RunHistory.TargetFrameworkOf(LoadedIn(testDir));
            if (CatalogFrameworkMismatch(TargetCompiles.CatalogFramework(catFile), loaded) is { } mismatch)
            {
                SetupLog.Refuse($"the mutant catalog describes {TargetFileName} built for {mismatch.Catalog}, but the "
                    + $"tests load it built for {mismatch.Loaded}: its verdicts would land on the wrong mutants. Rerun, "
                    + "or pass --target-framework for the framework the tests load");
                Cache.Invalidate();
                return null;
            }
            var catalog = BuildTooling.LoadCatalog(catFile);
            Cache.Commit();
            if (TfMismatch(Tf, loaded) is { } other)
            {
                SetupLog.Line($"  ! the tests load {TargetFileName} built for {other}, not {Tf}: that build is what "
                    + "was instrumented and tested; pick the tests' framework, or a test project that targets it, to change it");
            }
            UpToDate = Cache.CanReuse && File.GetLastWriteTimeUtc(catFile) == CatalogBefore;
            return catalog;
        }
    }

    /// <summary>The single-pass build's request: the run's targets as a list (ADR 0002), each from its own request, so
    /// every compile looks itself up by its output file name. A single target is a list of one.</summary>
    static InstrumentationRequest TargetList(IReadOnlyList<SinglePassTarget> targets) =>
        targets[0].Request with
        {
            CatalogPath = "",
            OnlyAssembly = "",
            OnlyTargetFramework = "",
            Targets = targets.Select(t => new InstrumentationTarget(t.Project, t.Request.OnlyAssembly,
                t.Request.OnlyTargetFramework, t.Request.CatalogPath)).ToList(),
        };

    /// <summary>The framework the tests loaded, when it isn't the <paramref name="tf"/> mutato resolved: a test
    /// project references its own best match among the target's TFMs, whatever --tf says (#522). Null when they agree
    /// or either is unknown.</summary>
    internal static string? TfMismatch(string tf, string loaded)
    {
        if (loaded.Length == 0 || !tf.StartsWith("net", StringComparison.OrdinalIgnoreCase) || tf.Length < 4
            || !char.IsAsciiDigit(tf[3]) || tf.Contains("standard", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var version = tf[3..].Split('-')[0];
        // net8.0 is .NETCoreApp,Version=v8.0; net48 is .NETFramework,Version=v4.8.
        var expected = version.Contains('.')
            ? ".NETCoreApp,Version=v" + version
            : ".NETFramework,Version=v" + string.Join('.', version.ToCharArray());
        return string.Equals(loaded, expected, StringComparison.OrdinalIgnoreCase) ? null : loaded;
    }

    /// <summary>The catalog's framework and the loaded assembly's, when both are known and differ (#605): the
    /// catalog then numbers another compile's mutants. Null when they agree or either is unknown.</summary>
    internal static (string Catalog, string Loaded)? CatalogFrameworkMismatch(string catalog, string loaded) =>
        catalog.Length > 0 && loaded.Length > 0 && !string.Equals(catalog, loaded, StringComparison.OrdinalIgnoreCase)
            ? (catalog, loaded)
            : null;

    /// <summary>Whether the build wrote <paramref name="catFile"/>, last written at <paramref name="before"/> when it
    /// started (default: absent).</summary>
    /// <summary><paramref name="objDll"/> when it was written at or after <paramref name="started"/>: the build compiled
    /// it. Only the framework the wrapper was asked to instrument: another framework's compile passes through plain on
    /// purpose. Null when it wasn't compiled.</summary>
    internal static string? CompiledSince(string objDll, DateTime started) =>
        File.Exists(objDll) && File.GetLastWriteTimeUtc(objDll) >= started ? objDll : null;

    /// <summary>Whether the wrapper instrumented the target in the build that started at <paramref name="started"/>,
    /// where no compile ledger says so (fsc-mutato keeps none): it rewrote the catalog, or wrote a recovery record. A
    /// bail deletes the catalog and leaves only the record (#865 review), which must reach its reason, not read as a
    /// compile the wrapper passed through.</summary>
    internal static bool WrapperRanSince(string catFile, DateTime catalogBefore, DateTime started) =>
        RewrittenSince(catFile, catalogBefore)
        || File.Exists(InstrumentationRecovery.PathFor(catFile))
        && File.GetLastWriteTimeUtc(InstrumentationRecovery.PathFor(catFile)) >= started;

    static bool RewrittenSince(string catFile, DateTime before) =>
        File.Exists(catFile) && File.GetLastWriteTimeUtc(catFile) != before;

    static bool HasCatalog(string catFile) => File.Exists(catFile) && new FileInfo(catFile).Length > 0;

    /// <summary>
    /// Compile plain every project of the tests' graph that an earlier run instrumented as its target and this run
    /// doesn't (#628). Nothing else would: MSBuild finds it up to date, the tests load its woven mutants, and their ids
    /// are the same small numbers as this run's. Found by the stamp that run left in its obj/mutato, so a project no run
    /// targeted costs a directory probe and nothing more; the stamp goes too, since it vouched for the woven build.
    /// </summary>
    static void ForgetFormerTargets(BuildTooling bt, string testsProject, IReadOnlyCollection<string> targets)
    {
        var keep = targets.Append(testsProject).Select(PathCanon.Full).ToHashSet(PathCanon.Comparer);
        foreach (var project in ProjectDiscovery.ReferenceClosure([testsProject], built: true).Select(PathCanon.Full))
        {
            var stamp = InstrumentCache.StampPath(
                Path.Combine(Path.GetDirectoryName(project)!, "obj", "mutato"), bt.Configuration);
            if (keep.Contains(project) || !File.Exists(stamp))
            {
                continue;
            }

            // Each framework's own output path, read rather than derived from one: a project can name its output per
            // framework, and the stamp goes below, so a woven file left in one of them would never be found again.
            // A former target is rare and is cleared once, so the evaluation per framework is cheap.
            var tfms = bt.DetectTfms(project);
            foreach (var tf in tfms.DefaultIfEmpty(""))
            {
                var props = bt.GetProps(project, tf, "TargetFileName", "IntermediateOutputPath",
                    "MSBuildProjectDirectory");
                var objDll = props[0].Length == 0
                    ? null
                    : Path.Combine(props[2], props[1].Replace('\\', Path.DirectorySeparatorChar), props[0]);
                if (objDll is not null && File.Exists(objDll))
                {
                    File.Delete(objDll);
                }
            }
            try
            {
                File.Delete(stamp);
            }
            catch (IOException)
            {
                // The forced compile is what matters; a stamp left behind no longer matches its assembly (#628).
            }
            SetupLog.Line(
                $"  {Path.GetFileName(project)}: an earlier run instrumented it as its target; compiling it plain");
        }
    }

    /// <summary>Delete the target's obj assembly in every TFM, so the next build compiles it through the wrapper.
    /// The count deleted.</summary>
    static int ForceTargetCompile(string objDll, string tf, IEnumerable<string> tfms)
    {
        var forced = ObjAssembliesOfEveryTfm(objDll, tf, tfms).Where(File.Exists).ToList();
        foreach (var dll in forced)
        {
            File.Delete(dll);
        }
        return forced.Count;
    }

    /// <summary>The target's obj assembly at <paramref name="objDll"/> and at the same path for each of its other
    /// TFMs. The TFM names the assembly's own directory or its parent, alone (<c>Debug/net10.0</c>,
    /// <c>Debug/net10.0/linux-x64</c> under a RuntimeIdentifier) or as a <c>_</c>-separated part (<c>debug_net10.0</c>,
    /// <c>debug_net10.0_linux-x64</c>: artifacts output); what's below it stays as it is. No higher: a TFM-named
    /// directory above the output tree (<c>/repo/net8.0/obj/custom/</c>) belongs to something else. Only
    /// <paramref name="objDll"/> when neither names the TFM (a multi-targeted IntermediateOutputPath without one would
    /// have its TFMs overwrite each other anyway).</summary>
    internal static IEnumerable<string> ObjAssembliesOfEveryTfm(string objDll, string tf, IEnumerable<string> tfms)
    {
        yield return objDll;
        if (tf.Length == 0)
        {
            yield break;
        }
        var below = new List<string> { Path.GetFileName(objDll) };
        var dir = Path.GetDirectoryName(objDll);
        for (var level = 0; level < 2 && !string.IsNullOrEmpty(dir); level++, dir = Path.GetDirectoryName(dir))
        {
            var name = Path.GetFileName(dir);
            if (name.Length == 0)
            {
                yield break; // reached the root
            }
            if (TfmIn(name, tf) is { } at)
            {
                var parent = Path.GetDirectoryName(dir)!;
                foreach (var other in tfms.Where(t => !string.Equals(t, tf, StringComparison.OrdinalIgnoreCase)))
                {
                    yield return Path.Combine([parent, name[..at] + other + name[(at + tf.Length)..], .. below]);
                }
                yield break;
            }
            below.Insert(0, name);
        }
    }

    // Where tf sits in a directory name as a whole '_'-separated part: net10.0, debug_net10.0, debug_net10.0_linux-x64.
    static int? TfmIn(string name, string tf)
    {
        for (var at = name.IndexOf(tf, StringComparison.OrdinalIgnoreCase); at >= 0; at = name.IndexOf(
            tf,
            at + 1,
            StringComparison.OrdinalIgnoreCase))
        {
            var end = at + tf.Length;
            if ((at == 0 || name[at - 1] == '_') && (end == name.Length || name[end] == '_'))
            {
                return at;
            }
        }
        return null;
    }

    /// <summary>The "target obj assembly not found" warning, once the build is done: only when a skip was
    /// <paramref name="suspected"/> before it (<see cref="UpToDateSkipPlausible"/>) and the build then didn't compile
    /// the target. A build that compiled it instrumented it, so the warning would only be noise: the first build after
    /// a TFM change gave it, then instrumented fine (#772).</summary>
    internal static string? ObjMissingWarning(string objDll, bool suspected, bool compiled) =>
        suspected && !compiled
            ? $"  ! target obj assembly not found ({objDll}) — an up-to-date target may have skipped instrumentation"
            : null;

    // Whether MSBuild could plausibly skip the target's Csc as up to date even though the
    // obj assembly mutato derived is absent — the condition the "target obj assembly not
    // found" warning exists for. A compile can only be skipped when a previous build left
    // outputs of this configuration in this output tree: an existing configuration dir
    // (obj/mutato/<--configuration>/<tf>/ — or the real obj/<cfg> under --shared-output) means
    // some TFM of this target HAS built here, and the assembly being absent at the derived path
    // is exactly the derived-path-vs-built-path divergence to shout about (#78: a phantom
    // obj/<tf>/ path while the really-built TFM sat up to date next door). Nothing of this
    // configuration means the target has never built in this tree, the compile cannot be
    // skipped — and warning would make every first run open with a `!` about a state that is
    // simply normal.
    //
    // Artifacts output (UseArtifactsOutput) folds the configuration and TFM into ONE lower-case
    // pivot dir, obj/mutato/debug/ or obj/mutato/debug_<tf>/, so the dir above it is obj/mutato
    // itself, which mutato creates before the first build. There the configuration's outputs are
    // the sibling pivots: <cfg> and <cfg>_<any tfm> (#574: Pidgin's first run, Kevlar's in #395).
    internal static bool UpToDateSkipPlausible(string objDll, string tf)
    {
        var dir = Path.GetDirectoryName(objDll);
        var leaf = Path.GetFileName(dir);
        var parent = Path.GetDirectoryName(dir);
        if (string.IsNullOrEmpty(leaf) || string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            return false;
        }
        if (tf.Length > 0 && leaf.Equals(tf, StringComparison.OrdinalIgnoreCase))
        {
            return true; // obj/<cfg>/<tf>/: the configuration dir is the parent, and it exists
        }
        var cfg = tf.Length > 0 && leaf.EndsWith("_" + tf, StringComparison.OrdinalIgnoreCase)
            ? leaf[..^(tf.Length + 1)]
            : leaf;
        return Directory.EnumerateDirectories(parent).Select(Path.GetFileName).Any(n =>
            string.Equals(n, cfg, StringComparison.OrdinalIgnoreCase)
            || n!.StartsWith(cfg + "_", StringComparison.OrdinalIgnoreCase));
    }

    // The red-baseline causes that are not a broken test and that the failure list cannot
    // reveal on its own: a suite only green optimised (#389 — Kevlar's GC-lifetime test,
    // Dekaf's zero-allocation ValueTask assertion; Debug extends local lifetimes and its async
    // state machines are classes), and, since the code under test is compiled optimized by
    // default, a test only green UNoptimized (a debugger-length lifetime, an exact stack depth or
    // trace). Offered only under the default configuration, since a user who already chose one
    // has already been down this road.
    internal static string? ConfigurationHint(string configuration, bool optimized) =>
        !string.Equals(configuration, BuildTooling.DefaultConfiguration, StringComparison.OrdinalIgnoreCase) ? null
            : optimized
                ? "built in Debug with the code under test optimized: if a test needs unoptimized code (an object kept alive to the end of its method, an exact stack depth or trace), try --no-optimize; if the suite's own CI tests Release, try --configuration Release."
                : "built in Debug: if the suite's own CI tests Release (allocation, GC-lifetime or timing assertions), try --configuration Release.";

    // The types csc-mutato and fsc-mutato compile into the code under test, as a failure would name them.
    [GeneratedRegex(@"(?<![\w.])Mutato\.(MutantContext|Mutation(Loop|Stack|Timeout|Envelope)Exception)\b")]
    private static partial Regex InjectedType();

    // The injected runtime failing in the test, rather than being found by it: its frame in a stack trace, its type
    // initializer, or one of its exceptions thrown.
    [GeneratedRegex(
        @"\bat Mutato\.MutantContext\.|type initializer for 'Mutato\.|(?<![\w.])Mutato\.Mutation(Loop|Stack|Timeout|Envelope)Exception:")]
    private static partial Regex InjectedRuntimeFailed();

    // A red baseline whose failure names the injected runtime (#826). Usually the test scanned the library's own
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

    // Two-step: a prebuilt --tests dll — instrument the target on its own, then swap the
    // instrumented assembly into the test directory.
    private static BuildOutput? BuildTwoStep(RunPlan plan)
    {
        var bt = plan.Bt;
        var targetTfms = bt.DetectTfms(plan.Project);
        var tests = Path.GetFullPath(plan.Tests!);
        if (!File.Exists(tests))
        {
            Console.Error.WriteLine($"tests not found: {tests}");
            return null;
        }
        var tf = TfmPolicy.Resolve(targetTfms, plan.Tf, tests, null);
        if (TfmPolicy.UnsupportedTarget(tf, Path.GetFileName(plan.Project)) is { } unsupported)
        {
            Console.Error.WriteLine(unsupported);
            return null;
        }
        var targetFileName = bt.GetProp(plan.Project, tf, "TargetFileName");
        if (targetFileName.Length == 0)
        {
            Console.Error.WriteLine($"could not resolve TargetFileName for {plan.Project} ({tf})");
            return null;
        }
        // Nothing above said what this run is about to mutate.
        SetupLog.Identity(Identity(plan, targetFileName, tf, Path.GetFileName(tests),
            RunHistory.TargetFrameworkOf(tests) is { Length: > 0 } loaded ? loaded : "prebuilt"));
        var target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(tests)!, targetFileName));
        if (!bt.IsInIsolatedOutput(target))
        {
            // Reachable only via an explicit --tests <dll>: the user pointed us
            // at build output we did not produce, so the instrumented swap lands there. Same
            // reasoning as the --shared-output warning — after the run nothing can tell.
            SetupLog.Urgent($"  ! instrumenting in place: {target} will hold a MUTATED assembly after this run "
                            + "(--test-assembly points outside mutato's private output tree). Rebuild or clean "
                            + "that directory before packaging.");
        }
        // No framework filter here: this build compiles the target alone, for tf, so there's no second compile to
        // keep out of the catalog (#605 is the single-pass graph's problem). BuildTooling still guards against one.
        if (bt.InstrumentFromSource(plan.Project, tf, plan.Request(targetFileName), target) is not { } instrumented)
        {
            return null; // bailed to pass-through; BuildTooling already said why
        }
        return new BuildOutput(tests,
            [new BuiltPart(plan.Project, targetFileName, instrumented.Catalog, target, instrumented.Recovery,
                instrumented.Generated)]);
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
    /// <param name="remembered">The run history's answer for the second pass, by the host the worker reports
    /// (#549): when it gives one, the default pass isn't run.</param>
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
        // pass, it says whether the suite writes there (#880). The copy is held here, not by the worker, so a worker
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
        // The second unmutated pass (#170) rides the SAME worker, before BYE: the point is a
        // process that has already run the suite once, and a fresh worker would defeat that.
        RecheckResult? recheckResult = null;
        string? recheckFile = null;
        // A suite quirk that could not be applied (SuiteQuirks: e.g. a Verify too old to relax its
        // unique-prefix check) leaves the suite unable to run twice in one process — the failure the
        // second pass exists to measure. Run it then even unasked: the alternative is warm verdicts
        // falsely Killed with nothing on the page saying so.
        var unappliedQuirk = quirks.FirstOrDefault(q => q.Outcome != SuiteQuirks.Outcome.Applied);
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

    // The warm phase: coverage-filtered mutants sharded across N worker lanes.
    // A mutant that hangs (Polly is a timeout/retry library — many mutants make a
    // delay/wait BLOCK, not spin, so the loop guard can't catch them) is a TIMEOUT
    // KILL. The budget is ADAPTIVE per mutant: k × the baseline runtime of its
    // covering tests, floored/ceilinged — so a mutant covered by fast tests is
    // killed in ~2s while a genuinely slow one gets headroom (no false timeouts).
    // The worker cancels cooperatively at that budget (no respawn where the test
    // honours cancellation); only truly-stuck native waits hit the orchestrator's
    // outer deadline and get hard-killed + respawned.
    /// <summary>A kill that named a snapshot file, and so isn't settled yet. <see cref="Failures"/> are the
    /// tests that failed that way; empty when the run couldn't name them (a bare exec).
    /// <see cref="SuiteFinished"/> says every other test in the run passed.</summary>
    /// <summary>The snapshot survivor recheck's one run at a time (#772): <see cref="Turn"/> is held from a worker's
    /// run until it has exited. Once a worker outlives its kill, nothing is known to have stopped writing the snapshot
    /// files, so the gate is <see cref="Broken"/> and every later turn runs nothing (<see cref="Unsafe"/> of them).
    /// </summary>
    private sealed class SnapshotRunGate : IDisposable
    {
        public readonly SemaphoreSlim Turn = new(1);
        public int Unsafe;
        private volatile bool broken;

        public bool Broken => broken;

        public void Break() => broken = true;

        public void Dispose() => Turn.Dispose();
    }

    private sealed record SnapshotKill(Mutant M, IReadOnlyList<(string Uid, string File)> Failures, bool SuiteFinished);

    /// <summary>A timeout kill the scoring sweep held back as no verdict (#858, #854): the mutant, its envelope ceiling,
    /// whether no test of its own had started, how many times its tests' own time the limit that ended it allowed (0 when
    /// unknown), the kill it would have scored, which stands if the re-score doesn't reach it, and whether that was a
    /// hard kill (<paramref name="Hard"/>) or a timeout the worker answered (cooperative, or a deadline guard's), and
    /// whether another lane's worker spun the CPU while it ran (<paramref name="Spun"/>, <see cref="SpinWatch"/>).</summary>
    private sealed record HeldKill(Mutant M, int Envelope, bool NoTest, int Margin, Verdict Killed, bool Hard,
        bool Spun = false);

    /// <summary>What running failed tests alone showed, by mutant id. A mutant in neither set had every
    /// test pass.</summary>
    private sealed class AloneResults
    {
        public readonly ConcurrentDictionary<int, byte> Failed = new();
        public readonly ConcurrentDictionary<int, byte> NoAnswer = new();
        /// <summary>The test that failed for each of <see cref="Failed"/>, and what it said.</summary>
        public readonly ConcurrentDictionary<int, (string Uid, string? Detail)> Killers = new();
    }

    /// <summary>Whether a sweep reads each mutant in a worker no other mutant ran in: the rechecks that re-decide a
    /// reading, and have no clean replay or unreached re-read of their own to catch what an earlier mutant left cached
    /// (#858).</summary>
    internal static bool FreshWorkerEach(SweepKind kind) =>
        kind is SweepKind.SharedFailureRecheck or SweepKind.AloneRescore;

    internal enum SweepKind
    {
        /// <summary>The pass that scores the run.</summary>
        Scoring,
        /// <summary>The isolation audit: its own ledger, in the opposite order.</summary>
        Audit,
        /// <summary>Kills that named a snapshot file, decided again with nothing else running.</summary>
        SnapshotRecheck,
        /// <summary>Kills taken as read whose failure a fresh worker later failed to repeat for another mutant
        /// (<see cref="SharedFailures{T}"/>), each decided again in a fresh worker.</summary>
        SharedFailureRecheck,
        /// <summary>Hard kills the scoring sweep held back as no verdict (<see cref="AloneRescore"/>), each read again
        /// on one lane once nothing else runs (#858).</summary>
        AloneRescore
    }

    private sealed class WarmSweep
    {
        // Outer read deadline = the budget the worker is already honouring + this grace.
        private const int ResGraceMs = 1500;

        private string SweepTag => sweepKind switch
        {
            SweepKind.Audit => SweepTags.Audit,
            SweepKind.SnapshotRecheck => SweepTags.Snapshot,
            SweepKind.SharedFailureRecheck => SweepTags.SharedFailure,
            SweepKind.AloneRescore => SweepTags.Alone,
            _ => SweepTags.Scoring
        };

        /// <summary>The phase this sweep's work is traced under. Set before each run of it, because a
        /// sweep's snapshot recheck happens in a later phase than its scoring.</summary>
        public Activity? TracePhase
        {
            get; set;
        }

        private readonly WorkerPool pool;
        private readonly RunUi ui;
        // Private per-sweep copy of the coverage map, covering tests sorted fastest-first: bail
        // ends a run at the first failure, and a cheap test kills just as dead as an expensive
        // one. A copy because building a scheduler must not reorder the caller's CoverageData —
        // the map the report sinks receive stays exactly as the coverage pass wrote it.
        private readonly Dictionary<int, string[]> covTests;
        // The classes of a mutant's covering tests, as --exclude-test-class takes them.
        private readonly Func<Mutant, IEnumerable<string>> classesOf;
        // The per-mutant budget arithmetic (adaptive/inactivity/envelope), extracted so it is
        // unit-testable without a sweep — see SweepBudget.
        private readonly SweepBudget budget;
        private readonly ConcurrentQueue<Mutant> queue;
        private readonly CancellationToken abort;
        // Mutants also hit outside any test (#387), and where the ones that get through their named
        // tests go next. Empty for a sweep with nothing to confirm, and for the audit.
        private readonly IReadOnlySet<int> confirmCold;
        private readonly ChannelWriter<Mutant>? coldQueue;
        // Mutants hit off their test's flow, attributed to the running test: decided warm, but a kill
        // repeats in a fresh worker as a warm-first one does.
        private readonly IReadOnlySet<int> rereadKills;
        // The warm-first mutants there for a hit under a type initializer alone (#825). Only their survivors owe the cold
        // run: a kill is the mutant's own code failing a test in it, as any warm kill is, so it isn't read twice.
        private readonly IReadOnlySet<int> typeInitFirst;
        // Where this sweep's verdicts land. The run's ledger for the scoring pass; the audit
        // pass records into its own, so re-deciding a mutant never disturbs a reported verdict.
        private readonly VerdictLedger ledger;
        // The audit re-decides mutants the live dashboard has already drawn as finished, so it
        // stays off the UI's lane/progress channel — its own result is a summary row, not a
        // second trip through the progress bar.
        private readonly bool auditPass;
        private readonly SweepKind sweepKind;
        // Known killers that failed alone with no mutant active, by the uids tried (#501): never evidence.
        // Lazy, because GetOrAdd can run its factory more than once for one key, and each run starts a worker.
        private readonly ConcurrentDictionary<string, Lazy<Task<bool?>>> passesAlone = new(StringComparer.Ordinal);
        public int KnownKills, KnownKillMisses, KnownKillersUntrusted, KillsTrusted;
        // The cold probe's tally: the tests that have killed mutants of each declaring type this run, and how often.
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, int>> killersByType =
            new(StringComparer.Ordinal);
        // ProbeKills: cold mutants the probe killed. ProbeMisses: those it tried and couldn't, so the suite decided
        // them. ProbeShelved: those it didn't try because too many before them missed.
        public int ProbeKills, ProbeMisses, ProbeShelved;
        private readonly Dictionary<string, double> caseMs;
        // The coverage pass's tests that skip themselves at run time (#606): each RUN marks them, and a run's skips
        // count as having run for those alone.
        private readonly CoverageData baseline;
        private readonly IReadOnlyDictionary<int, string[]> knownKillers;
        // Kills the history saw before on the same known test (#502): no second reading when this run's repeats it.
        private readonly IReadOnlySet<int> trustedKills;
        // Warm mutants the history saw survive last run (#519): a kill now is read again in a fresh worker.
        private readonly IReadOnlySet<int> survivedLastRun;
        public int SurvivorRechecks, SurvivorKillsOverturned;
        // Warm mutants the history saw killed under the same code and tests (#611): a survivor now is read again in a
        // fresh worker, where no earlier mutant has filled a cache the mutant would build.
        private readonly IReadOnlySet<int> killedLastRun;
        public int KillRechecks, KillRechecksOverturned, KillRechecksToCold;

        /// <summary>Warm survivors read again in a fresh worker because their own point didn't run in some or all of their
        /// passing tests (#569), how many of them never ran it at all, and how many still didn't in the fresh worker; how
        /// many were killed there, and how many of those kills nothing vouched for, so a cold run decides; and how many of
        /// those that didn't run it in the fresh worker either passed there, so a cold run decides them too (#855); and the
        /// survivors that never ran their point in their first run, already in a fresh worker, sent to a cold run (#855).
        /// </summary>
        public int UnreachedRechecks, UnreachedNever, UnreachedFreshNever, UnreachedOverturned, UnreachedToCold, UnreachedFreshNeverToCold, UnreachedFirstFreshToCold;

        /// <summary>The unreached recheck (#569) is on unless MUTATO_UNREACHED_RECHECK=0.</summary>
        public static readonly bool UnreachedRecheckOn = EnvKnobs.UnreachedRecheck.Value != "0";

        /// <summary>First-touch survivors left warm read again in a fresh worker (#701), how many of those ran more tests
        /// than their own covering ones, how many still didn't run their own code there, how many were killed there, and
        /// how many of those kills nothing vouched for, so a cold full-suite run decides.</summary>
        public int FirstTouchReads, FirstTouchReadsWidened, FirstTouchReadNever, FirstTouchReadKills, FirstTouchReadToCold;

        /// <summary>First-touch reads whose kill was voided (#701): the file's tests also failed in the read's order with
        /// no mutant active, so the warm pass stands.</summary>
        public int FirstTouchReadsVoided;

        /// <summary>The first-touch read (#701) is on unless MUTATO_FIRST_TOUCH_READ=0.</summary>
        public static readonly bool FirstTouchReadOn = EnvKnobs.FirstTouchRead.Value != "0";

        // The first-touch read's tests (#701): every test covering a warm mutant in the same source file. A first-touch
        // mutant's own covering tests are whichever filled the cache first, often one test (Scriban's builtins
        // registry), and seldom the one that would see it; its file's tests mostly hold that one.
        private readonly ILookup<string, Mutant> warmByFile;
        private readonly ConcurrentDictionary<string, string[]> fileTests = new(StringComparer.Ordinal);

        // Whether each file's read tests pass in their order in a worker of their own with no mutant active, run once
        // per file the first time a read's kill needs it.
        private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> fileSetClean = new(StringComparer.Ordinal);

        /// <summary>Kills a first-touch read decided (#701): they rest on the file's tests, which the covering key doesn't
        /// hold, so the history records them with no killer and they are never reused.</summary>
        public readonly ConcurrentDictionary<int, byte> UnnamedKills = new();

        private async Task<bool> FileRunsCleanAsync(string[] uids, Activity? span)
        {
            var (started, result) = await RunFreshAsync(0, uids, "first-touch-read-control", span);
            return started && result is { Failed: 0, Cancelled: false } r && !r.UnderRan(uids.Length);
        }

        private static string FileOf(Mutant m) => m.Source?.File ?? m.DeclaringType;

        // Each sibling's tests fastest first before the union is, as measured (#701): the sort is stable, so tests of
        // equal time keep that order, and an order-dependent suite (Humanizer's inflections) kills by it.
        private string[] FileTests(Mutant m) => fileTests.GetOrAdd(FileOf(m), f => warmByFile[f]
            .SelectMany(o => baseline.Map[o.Id].Where(u => u != CoverageMap.Sentinel)
                .OrderBy(u => caseMs.GetValueOrDefault(u)))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(u => caseMs.GetValueOrDefault(u))
            .ToArray());

        /// <summary>The mutants a fresh read sent on to a cold full-suite run (#611): the history records them as cold,
        /// since the whole suite decided them.</summary>
        public readonly ConcurrentDictionary<int, byte> KillRecheckCold = new();

        /// <summary>MUTATO_KILL_RECHECK_CONTROL=fail takes every fresh read's kill as unvouched for, so it goes on to a
        /// cold run: for fixtures, whose tests can't fail alone on cue; never a real run's setting.</summary>
        private static readonly bool KillRecheckControlFails =
            EnvKnobs.KillRecheckControl.Value == "fail";
        // Clean replay (#568): a warm kill's failing test runs again in the same worker with no mutant active. On a
        // first reading, a failure there means the worker fails it whatever the mutant does (an earlier mutant built a
        // cached object, a leaked thread wrote to the console), so the worker is replaced and the mutant re-decided in a
        // fresh one. On a kill already decided in a fresh worker, it means the mutant left the worker failing its own
        // killer: the verdict stands and the worker is replaced before the next mutant inherits it.
        // MUTATO_CLEAN_REPLAY=0 turns it off.
        public static readonly bool CleanReplayOn = EnvKnobs.CleanReplay.Value != "0";
        public int CleanReplays, CleanReplayFails, CleanReplayOverturned, CleanReplayRecycles, CleanReplaysTrusted, CleanReplayUnreplayable;
        /// <summary>Re-decided fresh after a failed clean replay, whose covering tests all passed there, so a cold
        /// full-suite run decides between an earlier mutant's leftovers and state the mutant builds up itself (#683).</summary>
        public int CleanReplaysToCold;
        /// <summary>The mutants <see cref="CleanReplaysToCold"/> counts: the whole suite decides them, so the cold phase
        /// tries no test of theirs alone first.</summary>
        public readonly ConcurrentDictionary<int, byte> CleanReplayCold = new();
        public long CleanReplayMs;
        /// <summary>Whether a test's replay can speak for a worker: checked once, the first time a replay fails after a
        /// kill decided in a fresh worker, by running the test twice alone in the replacement worker with no mutant
        /// active. A test that fails there (it needs a sibling's setup, or fails on a second run in one process) would
        /// otherwise cost every kill it scores two fresh workers, so its kills are not replayed.</summary>
        private readonly ConcurrentDictionary<string, bool> replayable = new(StringComparer.Ordinal);
        // Kills the history saw before on the same known test, under the same rules as trustedKills but for every warm
        // mutant: a repeat of one needs no replay.
        private readonly IReadOnlySet<int> replayTrusted;
        /// <summary>Mutants whose known killer didn't kill alone, for the history to stop trying (#501).</summary>
        public readonly ConcurrentDictionary<int, byte> KnownKillerMissed = new();
        /// <summary>Survivors the unreached recheck (#569) or the first-touch read (#701) would have read again but didn't
        /// settle: it was off, the run aborted first, or the read was voided. The history leaves them unrecorded, so a
        /// later run reads them rather than reusing a verdict that tested nothing.</summary>
        public readonly ConcurrentDictionary<int, byte> Unread = new();

        // Sweep-mechanics counters, frozen into a SweepStats by Stats() once RunAsync completes.
        public long WarmMs;
        public int TimeoutKilled, CrashKilled;
        /// <summary>Warm runs that answered, runs hard-killed with no test running (in the suite's set-up or teardown),
        /// and runs hard-killed otherwise (#820). Only the second: every warm run stuck in the suite's set-up or teardown, so its hard
        /// kills say nothing about the mutants, and the run gives no score.</summary>
        public int RunsAnswered, SetupHardKills, TestHardKills;
        /// <summary>Every replacement worker a lane started (<see cref="SwapWorkerAsync"/>): after a hard kill, a
        /// recycle, or to read a mutant again fresh. The recycle counters below say why for some of them.</summary>
        public int Respawns;
        // #110 / G-100 passed-count gate: reruns triggered by a would-be-survivor shortfall,
        // and the mutants whose covering tests never ran even after the rerun (scored Killed,
        // never a clean survivor).
        public int Requeued, UnderRanKilled;
        // Warm-first mutants this sweep could not kill, sent on to the cold phase (#387).
        public int ColdConfirmations, WarmFirstRechecks, OffFlowRechecks;
        // #297 drift watch: workers recycled on sustained rerun drift, workers recycled on a
        // burst of timeouts across distinct mutants, and mutants re-scored once by requeue-once.
        // All zero on a healthy run — which is what the CI guard (#302) asserts.
        public int DriftRecycles, BurstRecycles, TimeoutRequeues;

        // Lanes that have started a worker (#609); with lanesBetweenWorkers, what Lanes reads.
        private int lanesStarted;

        /// <summary>Lane workers replaced for holding more than <see cref="LaneCeilingBytes"/> (#609).</summary>
        public int MemoryRecycles;

        /// <summary>What a lane may hold after a mutant before it is replaced (<see cref="MemoryPlan.LaneCeilingBytes"/>);
        /// 0 for no ceiling.</summary>
        public long LaneCeilingBytes;

        private int memoryRecycleWarned;
        // Carried-exception contamination (see CarriedExceptions): kills re-decided in a fresh
        // worker because the first reading failed on an exception an earlier mutant threw, and
        // how many of those the fresh reading overturned.
        public int CarriedRedecided, CarriedOverturned;
        // The same watch for a failure repeated word for word (#647): kills re-decided in a fresh worker because
        // another mutant's kill, in another file or the same worker, had failed the same test with the same message,
        // and how many of those the fresh reading overturned. SharedSuspects: kills taken as read whose failure turned out suspect, for the recheck.
        private readonly SharedFailures<Mutant> sharedFailures = new();
        public int SharedRedecided, SharedOverturned;

        /// <summary>Whether this sweep checks repeated failures (<see cref="SharedFailureRecheck.OnFor"/>); set for the
        /// scoring sweep from the host its workers run.</summary>
        public bool SharedFailuresOn
        {
            get; init;
        }

        /// <summary>The first-touch mutants the scan left in a warm lane over its reroute budget (#567), which the
        /// unreached recheck leaves to #701; set for the scoring sweep.</summary>
        public IReadOnlySet<int> FirstTouchLeftWarm
        {
            get; init;
        } = new HashSet<int>();
        public readonly ConcurrentBag<Mutant> SharedSuspects = new();
        private int recycleWarned, requeueWarned, carriedWarned;
        // Requeue-ONCE bookkeeping, sweep-wide rather than per worker: a mutant that coop-times
        // out gets exactly one confirmation rerun, wherever it lands next.
        private readonly ConcurrentDictionary<int, byte> requeuedOnce = new();
        /// <summary>Kills whose failure named a snapshot file: provisional until decided alone.</summary>
        /// <summary>By mutant id: one entry each, so a later sweep's reading of a mutant (the shared-failure recheck)
        /// replaces its earlier one.</summary>
        public readonly ConcurrentDictionary<int, SnapshotKill> SnapshotKills = new();

        /// <summary>Snapshot kills the shared-failure recheck withdrew, kept for what they saw: which tests wrote
        /// which files, for the snapshot survivors' recheck. No longer kills to re-decide.</summary>
        public readonly ConcurrentBag<SnapshotKill> SnapshotWithdrawn = new();
        public readonly ConcurrentBag<(Mutant m, int ceiling)> HardKills = new();

        /// <summary>Timeout kills this sweep held back as no verdict, by mutant id, for a reading alone once the sweep is
        /// over (<see cref="AloneRescore"/>, #858, #854).</summary>
        public readonly ConcurrentDictionary<int, HeldKill> HeldForAlone = new();

        /// <summary>Mutants the alone re-score left unscored: no test of theirs started there either (#858).</summary>
        public int NoTestTwice;

        /// <summary>The lanes whose worker spun the CPU, and when (#854): set on the scoring sweep, which samples each
        /// lane's worker while it runs. Null: not watched.</summary>
        public SpinWatch? Spin
        {
            get; init;
        }

        /// <summary>Mutants the alone re-score reads whatever the streak: their kill came beside another lane's spin
        /// (#854), so hanging again doesn't count towards <see cref="AloneRescore.StreakToStop"/>.</summary>
        public IReadOnlySet<int> StreakExempt
        {
            get; init;
        } = new HashSet<int>();

        // The worker each lane last ran in, for the spin watch, and the sweep's own clock it samples on.
        private readonly ConcurrentDictionary<int, Worker> laneWorkers = new();
        private readonly Stopwatch sweepClock = Stopwatch.StartNew();
        private int spinWarned;

        // The alone re-score's run of reads that confirmed their kill, and whether it reached AloneRescore.StreakToStop:
        // the lane then takes no more mutants, and those left keep the kill they were first read with.
        private readonly AloneStreak aloneStreak = new();

        /// <summary>How the alone re-score's readings ended, as it read them (#858): hung again (hard-killed or timed out
        /// in a test), the worker crashed on its own, or killed as an under-run; and the mutants it took from its queue
        /// but never ran, for want of a fresh worker.</summary>
        public int AloneHung, AloneCrashed, AloneUnderRan;
        public readonly ConcurrentDictionary<int, byte> AloneNotStarted = new();
        private volatile bool stopAlone;

        /// <summary>Whether the alone re-score stopped on <see cref="AloneRescore.StreakToStop"/> confirmed kills in a
        /// row, rather than for want of a worker.</summary>
        public bool StoppedOnHangs => stopAlone;

        /// <summary>The mutants this sweep never took from its queue: what the alone re-score left once it stopped.</summary>
        public IReadOnlyCollection<Mutant> Untaken => queue.ToArray();

        /// <summary>How the alone re-score of <see cref="HeldForAlone"/> came out (#858).</summary>
        public AloneRescoreTally AloneTally;

        /// <summary>Every warm run of the sweep so far was hard-killed with no test running (#820), as
        /// <see cref="SweepStats.SystemicHardKills"/> reads it.</summary>
        public bool Systemic => RunsAnswered == 0 && TestHardKills == 0 && SetupHardKills > 0;

        /// <summary>Scores a held kill as it was read, as the sweep would have without holding it.</summary>
        public void ScoreHeld(HeldKill h, VerdictLedger ledger)
        {
            var k = h.Killed;
            ledger.Record(
                h.M.Id,
                k.Status,
                k.Millis,
                k.InferredReason,
                k.KilledBy,
                k.Reason,
                k.Overrun,
                k.DeadlineEnded);
            if (h.Hard)
            {
                Interlocked.Increment(ref CrashKilled);
                HardKills.Add((h.M, h.Envelope));
            }
            else if (k.Inferred)
            {
                // A cooperative timeout; a deadline guard's kill is a failing test, as the sweep counts it.
                Interlocked.Increment(ref TimeoutKilled);
            }
        }

        /// <summary>A recheck sweep's timeouts and run outcomes, as this sweep's: the run's timeout totals, hard-kill
        /// breakdown and systemic guard count them all.</summary>
        public void TakeTimeouts(WarmSweep recheck)
        {
            foreach (var hard in recheck.HardKills)
            {
                HardKills.Add(hard);
            }
            Interlocked.Add(ref CrashKilled, recheck.CrashKilled);
            Interlocked.Add(ref TimeoutKilled, recheck.TimeoutKilled);
            Interlocked.Add(ref RunsAnswered, recheck.RunsAnswered);
            Interlocked.Add(ref SetupHardKills, recheck.SetupHardKills);
            Interlocked.Add(ref TestHardKills, recheck.TestHardKills);
        }
        public readonly ConcurrentDictionary<int, int> BudgetOf = new(); // mutant id -> adaptive budget used (ms)

        /// <summary>The prediction's per-test dispatch term, for the run's own report of it.</summary>
        public double PerTestMs => budget.PerTestMs;
        public IReadOnlyList<(string Uid, double Ms)> OverCeiling => budget.OverCeiling();

        /// <summary>Each mutant this sweep runs and its predicted cost, for the progress line's time left (#573).
        /// </summary>
        public IReadOnlyDictionary<int, double> PredictedCosts() =>
            covTests.ToDictionary(kv => kv.Key, kv => budget.PredictedMs(kv.Value));

        /// <summary>This sweep's test classes by their share of its predicted time, largest first (#573).</summary>
        public IReadOnlyList<WarmTimeShare.Group> TimeShareByClass(CoverageData coverage) =>
            WarmTimeShare.Top(covTests.Values, caseMs, budget.PerTestMs, u => WarmTimeShare.ClassOf(u, coverage));

        public WarmSweep(WorkerPool pool, RunUi ui, CoverageData coverage, List<Mutant> warmCovered, int timeoutSec,
            double suiteWallMs, CancellationToken abort, VerdictLedger ledger, SweepKind kind = SweepKind.Scoring,
            (IReadOnlySet<int> Ids, ChannelWriter<Mutant> Queue)? confirmCold = null,
            IReadOnlySet<int>? rereadKills = null,
            IReadOnlyDictionary<int, string[]>? knownKillers = null,
            IReadOnlySet<int>? trustedKills = null,
            IReadOnlySet<int>? survivedLastRun = null,
            IReadOnlySet<int>? replayTrusted = null,
            IReadOnlySet<int>? killedLastRun = null,
            IReadOnlyList<Mutant>? fileSiblings = null,
            IReadOnlySet<int>? typeInitFirst = null)
        {
            this.killedLastRun = killedLastRun ?? new HashSet<int>();
            this.typeInitFirst = typeInitFirst ?? new HashSet<int>();
            this.survivedLastRun = survivedLastRun ?? new HashSet<int>();
            this.replayTrusted = replayTrusted ?? new HashSet<int>();
            this.knownKillers = knownKillers ?? new Dictionary<int, string[]>();
            this.trustedKills = trustedKills ?? new HashSet<int>();
            this.pool = pool;
            this.ui = ui;
            this.abort = abort;
            this.ledger = ledger;
            sweepKind = kind;
            auditPass = kind != SweepKind.Scoring;
            this.confirmCold = confirmCold?.Ids ?? new HashSet<int>();
            coldQueue = confirmCold?.Queue;
            this.rereadKills = rereadKills ?? new HashSet<int>();
            budget = new SweepBudget(coverage.CaseMs, coverage.CaseEnvelope, timeoutSec, suiteWallMs);
            caseMs = coverage.CaseMs;
            baseline = coverage;
            classesOf = m => covTests[m.Id].Select(u => WarmTimeShare.ClassOf(u, coverage)).OfType<string>()
                .Distinct(StringComparer.Ordinal);
            covTests = warmCovered.ToDictionary(m => m.Id,
                // "*" names no test, so a warm-first mutant runs its named tests alone. The test that killed
                // the mutant last run goes first (#501): bail then stops on it, where fastest-first would
                // pay for every cheaper test ahead of it.
                m =>
                {
                    var first = knownKillers?.GetValueOrDefault(m.Id) ?? [];
                    return coverage
                        .Map[m.Id]
                        .Where(u => u != CoverageMap.Sentinel)
                        .OrderBy(u => Array.IndexOf(first, u) is var i && i >= 0 ? i : int.MaxValue)
                        .ThenBy(u => coverage.CaseMs.GetValueOrDefault(u))
                        .ToArray();
                });
            warmByFile = (fileSiblings ?? warmCovered).ToLookup(FileOf, StringComparer.Ordinal);
            // LPT order: longest-budget (hang-prone, slow-suite) mutants first, so their waits
            // overlap the fast body across the pool instead of trailing into an idle drain.
            // The audit pass (#170) inverts it — SPT — for one reason: it must not reproduce the
            // first pass's lane composition, or it would re-derive the same contaminated verdicts
            // and report a clean bill of health. Inverting guarantees a different mutant reaches
            // each type first in each lane, which is exactly the variable under test. It costs
            // the LPT drain-tail optimisation, which the audit (a fraction of the catalog, run
            // while the cold phase is still going) can afford.
            // The alone re-score (#858) keeps its caller's order, most doubtful first, since it may stop part way.
            queue = new ConcurrentQueue<Mutant>(kind == SweepKind.AloneRescore
                ? warmCovered
                : kind == SweepKind.Audit
                    ? warmCovered.OrderBy(m => budget.AdaptiveMs(covTests[m.Id]))
                    : warmCovered.OrderByDescending(m => budget.AdaptiveMs(covTests[m.Id])));
        }

        /// <summary>Runs each named test by itself under its mutant. Tests that share a snapshot file run
        /// one after another, so nothing here can collide. <paramref name="freshWorkers"/> makes the mutant
        /// the first thing to touch its code, from before the suite is discovered. Each lane holds one worker at most, so this never has more
        /// test processes alive than the sweep did.</summary>
        public async Task<AloneResults> RunAloneAsync(IReadOnlyList<SnapshotKill> kills, int lanes, bool freshWorkers,
            CancellationToken abort)
        {
            var results = new AloneResults();
            var groups = new ConcurrentQueue<List<(Mutant M, string Uid)>>(GroupBySharedFile(kills));
            await Task.WhenAll(Enumerable.Range(0, lanes).Select(async lane =>
            {
                Worker? worker = null;
                while (groups.TryDequeue(out var group))
                {
                    foreach (var (m, uid) in group)
                    {
                        if (abort.IsCancellationRequested || results.Failed.ContainsKey(m.Id))
                        {
                            continue;
                        }

                        worker ??= await pool.SpawnAsync(freshWorkers ? m.Id : null, "alone");
                        if (worker is null)
                        {
                            results.NoAnswer[m.Id] = 0;
                            continue;
                        }

                        var r = await RunOnAsync(worker, m.Id, [uid], TracePhase, lane + 1, alone: uid);
                        if (r is { Failed: > 0, Cancelled: false, CarriedFrom: 0, GuardKill: false } failed
                            && failed.Detail?.Contains(
                                nameof(MutationTimeoutException),
                                StringComparison.Ordinal) != true)
                        {
                            results.Killers[m.Id] = (failed.KilledBy ?? uid, failed.Detail);
                            results.Failed[m.Id] = 0;
                        }
                        else if (r is not { Failed: 0, Cancelled: false } passed || passed.UnderRan(1))
                        {
                            // Out of budget proves nothing: a first run has all its JIT to do.
                            results.NoAnswer[m.Id] = 0;
                        }

                        // A worker that gave no answer, or holds a cached failure, can't go on.
                        if (freshWorkers || r is null or { CarriedFrom: > 0 })
                        {
                            worker.Kill("alone-done");
                            worker = null;
                        }
                    }
                }
                worker?.Kill("alone-done");
            }));

            return results;
        }

        /// <summary>One group per set of tests and files that overlap. A mutant can change the name a test
        /// writes to, so one test can turn up under two names and still mustn't run twice at once.</summary>
        private static IEnumerable<List<(Mutant M, string Uid)>> GroupBySharedFile(IReadOnlyList<SnapshotKill> kills)
        {
            var parent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            string Root(string x)
            {
                while (parent.GetValueOrDefault(x, x) is var up && !string.Equals(
                        up,
                        x,
                        StringComparison.OrdinalIgnoreCase))
                {
                    x = up;
                }
                return x;
            }

            var runs = kills.SelectMany(k => k.Failures.Select(f => (k.M, f.Uid, f.File))).ToList();
            foreach (var (_, uid, file) in runs)
            {
                parent[Root("test:" + uid)] = Root("file:" + file);
            }
            return runs.GroupBy(r => Root("file:" + r.File), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Select(r => (r.M, r.Uid)).ToList());
        }

        /// <summary>Decides a cold mutant on the test that killed it last run (#501), by <see cref="KillsAloneAsync"/>.
        /// Null means no kill here, and the cold run decides as it always has.</summary>
        public async Task<(string Uid, string? Detail)?> TryKnownKillerAsync(Mutant m, string[] uids, Activity? span,
            ColdBudget cold)
        {
            var (outcome, kill) = await KillsAloneAsync(m, uids, "known-killer", span, cold);
            span?.SetTag("known_killer", Tag(outcome));
            switch (outcome)
            {
                case Alone.Killed:
                    Interlocked.Increment(ref KnownKills);
                    TallyKiller(m, kill!.Value.Uid);
                    return kill;
                case Alone.NoKill:
                    Interlocked.Increment(ref KnownKillMisses);
                    KnownKillerMissed[m.Id] = 0;
                    return null;
                default:
                    // Not a miss: the killer never decided anything, so it isn't marked as failing alone for the next run.
                    return null;
            }
        }

        /// <summary>
        /// The cold probe: decides a cold mutant's kill in fresh workers started with it active, where a cold run
        /// would pay for the whole suite. TUnit's cold run is a bare exec that runs every test, while 72 of Kevlar's 76
        /// cold mutants die, 59 of them on one late-running test, so each kill cost the suite's 15 s.
        /// <para>
        /// <paramref name="typeTests"/> are the tests covering the mutant's declaring type. The likeliest killer, the
        /// one that has killed most mutants of that type this run, goes first, alone. If it doesn't kill, the rest
        /// run in one worker, likely killers first and then fastest-first, as many as fit in half a cold run
        /// (<see cref="ColdProbePlan.Within"/>), and stop at the first failure. That
        /// failure is evidence only once its test kills alone too; one from a test that fails alone with no mutant
        /// active hid the tests after it, which run again without it. Either way a kill counts only under the
        /// known-killer rule (<see cref="KillsAloneAsync"/>). Null for anything else, and the cold run decides.
        /// </para>
        /// <para>
        /// The probe stops trying once most of its tries have missed (<see cref="ColdProbePlan.ShelveAfter"/>): on a suite
        /// whose cold mutants mostly survive, each try is a worker spent before the cold run that decides anyway.
        /// </para>
        /// </summary>
        public async Task<(string Uid, string? Detail)?> ProbeColdAsync(Mutant m, string[] typeTests, Activity? span,
            ColdBudget cold)
        {
            // Again after the wait for a probe slot: the tries ahead of this one may have shelved the probe.
            if (!ProbeOpen(typeTests, span))
            {
                return null;
            }

            var tally = killersByType.GetValueOrDefault(m.DeclaringType);

            int Kills(string uid) => tally?.GetValueOrDefault(uid) ?? 0;

            var ranked = ColdProbePlan.Rank(typeTests, Kills, caseMs, FailsAloneUnmutated);
            if (ranked.Length == 0)
            {
                span?.SetTag("probe", "no tests");
                return null;
            }

            // The likeliest killer alone: one worker, where a hit is decided.
            var rest = ranked;
            if (Kills(ranked[0]) > 0)
            {
                var (likely, kill) = await KillsAloneAsync(m, [ranked[0]], "cold-probe", span, cold);
                switch (likely)
                {
                    case Alone.Killed:
                        return Probed(kill!.Value, "killed alone");
                    case Alone.NotTried:
                        span?.SetTag("probe", "not tried");
                        return null;
                }
                rest = ranked[1..];
            }

            // The rest together, stopping at the first failure, which must then kill alone. A failure from a test
            // that fails alone with no mutant active says nothing, and it stopped the run before the tests after
            // it: those run again without it, a few times at most.
            rest = ColdProbePlan.Within(rest, caseMs, cold.EstimatedRunMs);
            for (var set = 0; set < ColdProbePlan.SetRuns && rest.Length > 0; set++)
            {
                var (started, r) = await RunFreshAsync(m.Id, rest, "cold-probe-set", span, cold, coldTry: true);
                if (!started)
                {
                    span?.SetTag("probe", "not tried");
                    return null;
                }
                if (!IsCleanKill(r) || r!.Value.KilledBy is not { } by)
                {
                    break;
                }
                var (confirmed, kill) = await KillsAloneAsync(m, [by], "cold-probe-confirm", span, cold);
                if (confirmed == Alone.Killed)
                {
                    return Probed(kill!.Value, "killed");
                }
                if (confirmed == Alone.NotTried)
                {
                    // Nothing learned about the mutant, so not a miss: misses are what shelve the probe.
                    span?.SetTag("probe", "not tried");
                    return null;
                }
                span?.SetTag("probe_confirm", Tag(confirmed));
                if (confirmed != Alone.Untrusted)
                {
                    break;
                }
                rest = rest.Where(u => !string.Equals(u, by, StringComparison.Ordinal)).ToArray();
            }

            Interlocked.Increment(ref ProbeMisses);
            span?.SetTag("probe", "no kill");
            return null;

            (string Uid, string? Detail) Probed((string Uid, string? Detail) kill, string how)
            {
                Interlocked.Increment(ref ProbeKills);
                TallyKiller(m, kill.Uid);
                span?.SetTag("probe", how);
                return kill;
            }
        }

        /// <summary>Whether the probe tries a cold mutant with <paramref name="typeTests"/>: not when there are none, nor
        /// once it has been shelved (<see cref="ColdProbePlan.Shelved"/>). Tags <paramref name="span"/> with why not.
        /// </summary>
        public bool ProbeOpen(string[] typeTests, Activity? span)
        {
            if (typeTests.Length == 0)
            {
                span?.SetTag("probe", "no tests");
                return false;
            }
            if (ColdProbePlan.Shelved(Volatile.Read(ref ProbeMisses), Volatile.Read(ref ProbeKills)))
            {
                Interlocked.Increment(ref ProbeShelved);
                span?.SetTag("probe", "shelved");
                return false;
            }
            return true;
        }

        /// <summary>Whether this run has already seen <paramref name="uid"/> fail alone with no mutant active.</summary>
        private bool FailsAloneUnmutated(string uid) =>
            passesAlone.TryGetValue(uid, out var check) && check.IsValueCreated
            && check.Value is { IsCompletedSuccessfully: true, Result: false };

        private void TallyKiller(Mutant m, string uid) =>
            killersByType.GetOrAdd(m.DeclaringType, _ => new(StringComparer.Ordinal)).AddOrUpdate(
                uid,
                1,
                (_, n) => n + 1);

        /// <summary>What trying a test alone in a fresh worker showed. <c>NotTried</c>: no worker started, so nothing
        /// was learned. <c>Untrusted</c>: the test fails alone with no mutant active.</summary>
        private enum Alone
        {
            NotTried,
            Untrusted,
            Killed,
            NoKill
        }

        private static string Tag(Alone a) => a switch
        {
            Alone.NotTried => "not tried",
            Alone.Untrusted => "fails alone unmutated",
            Alone.Killed => "killed",
            _ => "no kill",
        };

        /// <summary>
        /// The known-killer rule: <paramref name="uids"/> alone, in a fresh worker started with the mutant active, so
        /// static initialization runs mutated as it does in a cold one-shot. Only a clean failure counts (not a
        /// timeout, a carried exception or a snapshot), and only from tests that pass alone with no mutant active,
        /// checked once per run: a test that depends on what ran before it fails alone whatever the mutant does. The
        /// worker gets <see cref="ColdProbePlan.ReadyTimeoutMs"/> to start, not <paramref name="cold"/>'s hard kill:
        /// the mutant is active through discovery, where a cold mutant's static initialization runs, and a hang there
        /// would otherwise be paid twice, here and again in the cold run that decides when this doesn't.
        /// </summary>
        private async Task<(Alone Outcome, (string Uid, string? Detail)? Kill)> KillsAloneAsync(Mutant m, string[] uids,
            string why, Activity? span, ColdBudget cold)
        {
            if (uids.Length == 0)
            {
                return (Alone.NotTried, null);
            }

            var control = string.Join('\u001f', uids);
            var check = passesAlone.GetOrAdd(control, _ => new Lazy<Task<bool?>>(() => PassesAloneAsync(uids, cold)));
            var trusted = await check.Value;
            if (trusted is null)
            {
                // No worker started, so nothing was learned: the next mutant with this killer checks it again.
                passesAlone.TryRemove(new KeyValuePair<string, Lazy<Task<bool?>>>(control, check));
                return (Alone.NotTried, null);
            }
            if (trusted == false)
            {
                return (Alone.Untrusted, null);
            }

            var (started, r) = await RunFreshAsync(m.Id, uids, why, span, cold, coldTry: true);
            if (!started)
            {
                return (Alone.NotTried, null);
            }
            return IsCleanKill(r) && r!.Value.KilledBy is { } by
                ? (Alone.Killed, (by, r.Value.Detail))
                : (Alone.NoKill, null);
        }

        /// <summary>A kill whose first failure came after a woven guard threw: the deadline, not an assertion,
        /// ended its run. The worker says so (RunResult.GuardKill), because not every host names the exception
        /// type in its failure text.</summary>
        private static bool IsGuardKill(RunResult r) => r is { Failed: > 0, Cancelled: false, GuardKill: true };

        // Not a guard kill: the worker's mark covers the hosts whose failure text carries only the
        // exception's message, and the text check the rest.
        private static bool IsCleanKill(RunResult? r) =>
            r is { Failed: > 0, Cancelled: false, CarriedFrom: 0, SnapshotFile: null, GuardKill: false } k
            && k.Detail?.Contains(nameof(MutationTimeoutException), StringComparison.Ordinal) != true;

        /// <summary>Null when no worker started to check it. The control worker gets the same start bound as the try
        /// it vouches for: it runs while that try holds a probe slot, ahead of the cold run that decides if it gives
        /// up.</summary>
        private async Task<bool?> PassesAloneAsync(string[] uids, ColdBudget cold)
        {
            var (started, r) = await RunFreshAsync(0, uids, "known-killer-control", TracePhase, cold,
                coldTry: true);
            if (!started)
            {
                return null;
            }

            var ok = r is { Failed: 0, Cancelled: false } p && !p.UnderRan(uids.Length);
            if (!ok)
            {
                Interlocked.Increment(ref KnownKillersUntrusted);
            }
            return ok;
        }

        /// <summary>Runs <paramref name="uid"/> alone twice in <paramref name="worker"/> with no mutant active (#568):
        /// true when both runs passed, false when one failed, null when the worker died, never answered or timed out.
        /// </summary>
        private async Task<bool?> ReplaysCleanTwiceAsync(Worker worker, string uid, Activity? span)
        {
            for (var i = 0; i < 2; i++)
            {
                var result = await RunOnAsync(worker, 0, [uid], span, alone: "clean-replay-vet");

                // No answer, or a cooperative timeout, says nothing about the test: a busy machine can cause either,
                // and a verdict here holds for every lane for the rest of the sweep.
                if (result is not { Cancelled: false } r)
                {
                    return null;
                }

                // A run that matched nothing is a false too: the replay sends the same test the same way, so it can
                // never pass there either, and each kill by it would cost two fresh workers for nothing.
                if (r is not { Failed: 0 } || r.UnderRan(1))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>One run of <paramref name="uids"/> in a worker of its own, started with <paramref name="mutantId"/>
        /// active (0: none) and killed afterwards. <c>Started</c> is false when no worker could be started, so the
        /// tests never ran; a started worker that dies or never answers ran them and has a null result.</summary>
        /// <param name="coldTry">A try ahead of a cold run, which follows if the worker doesn't start: it gets <see
        /// cref="ColdProbePlan.ReadyTimeoutMs"/> to start, not the cold run's hard kill, and memory counts it as one of
        /// the tries cold admission let through (#626).</param>
        private async Task<(bool Started, RunResult? Result)> RunFreshAsync(int mutantId, string[] uids, string why,
            Activity? span, ColdBudget? cold = null, bool coldTry = false)
        {
            var worker = cold is { } c
                ? await pool.SpawnAsync(mutantId == 0 ? null : mutantId, why,
                    readyTimeoutMs: coldTry
                        ? ColdProbePlan.ReadyTimeoutMs(pool.FirstReadyMs, c.HardKillMs)
                        : c.HardKillMs,
                    deadlineMs: c.DeadlineMs, freshTry: coldTry)
                : await pool.SpawnAsync(mutantId == 0 ? null : mutantId, why);
            if (worker is null)
            {
                return (false, null);
            }

            try
            {
                return (true, await RunOnAsync(worker, mutantId, uids, span, alone: why));
            }
            finally
            {
                worker.Kill(why);
            }
        }

        /// <summary>How long the run's first worker took to start: about what a fresh worker's run costs when its
        /// tests are few.</summary>
        public double FreshStartMs => pool.FirstReadyMs;

        /// <summary>The tests among <paramref name="uids"/> that pass with no mutant active, each in a worker of its
        /// own (<c>Alone</c>), and the same tests run together in one (<c>Together</c>, empty unless that run is clean).
        /// A test that fails there fails whatever the mutant does, so its failure can't decide one. Each set vouches
        /// only for the run shaped like it: one test alone, or exactly those tests in one worker.
        /// <para>
        /// Up to <paramref name="parallel"/> tests run at once, but never two that share a snapshot file
        /// (<paramref name="fileOf"/>: one file standing for every file a test was seen to write): one after another,
        /// those ran a fresh worker each in series, which on Shouldly's 256 snapshot tests took 95 s (E544).
        /// </para></summary>
        public async Task<(HashSet<string> Alone, string[] Together)> PassingAloneAsync(IReadOnlyList<string> uids,
            IReadOnlyDictionary<string, string> fileOf, int parallel, CancellationToken abort)
        {
            var alone = new HashSet<string>(StringComparer.Ordinal);
            var unstarted = false;
            using var gate = new SemaphoreSlim(Math.Max(1, parallel));

            async Task ControlAsync(IEnumerable<string> sharingAFile)
            {
                await gate.WaitAsync(CancellationToken.None);
                try
                {
                    foreach (var uid in sharingAFile)
                    {
                        if (Volatile.Read(ref unstarted) || abort.IsCancellationRequested)
                        {
                            return;
                        }

                        var (started, one) = await RunFreshAsync(0, [uid], "snapshot-control", TracePhase);
                        if (!started)
                        {
                            Volatile.Write(ref unstarted, true);
                            return;
                        }
                        if (one is { Failed: 0, Cancelled: false } passed
                            && !passed.UnderRan(1))
                        {
                            lock (alone)
                            {
                                alone.Add(uid);
                            }
                        }
                    }
                }
                finally
                {
                    gate.Release();
                }
            }

            await Task.WhenAll(uids
                .GroupBy(u => fileOf.GetValueOrDefault(u, u), StringComparer.OrdinalIgnoreCase)
                .Select(g => ControlAsync(g)));
            // Stopped short (a worker that wouldn't start, or Ctrl-C): what passed alone stands, and no worker is
            // started for the together run.
            if (unstarted || abort.IsCancellationRequested)
            {
                return (alone, []);
            }

            string[] together = [.. alone.Order(StringComparer.Ordinal)];
            if (together.Length == 0)
            {
                return (alone, []);
            }

            var (_, all) = await RunFreshAsync(0, together, "snapshot-control", TracePhase);
            return all is { Failed: 0, Cancelled: false } clean
                && !clean.UnderRan(together.Length)
                ? (alone, together)
                : (alone, []);
        }

        /// <summary>Runs <paramref name="uids"/> in a worker of its own, started with <paramref name="m"/> active so
        /// static initialization runs mutated as it does in a cold run. The test that failed cleanly and what it
        /// said, or null. Startup is held to <paramref name="cold"/>'s hard kill, not a fresh-worker try's shorter
        /// bound: this re-checks a survivor after its cold run, so nothing follows if it gives up.
        /// <para>
        /// Workers for several mutants may start side by side, but only the holder of <paramref name="oneRun"/> runs
        /// tests, and it holds it until its worker has exited: a worker that timed out or never answered may still be
        /// writing the snapshot files the next one reads. A worker still alive after its kill and the wait may still be
        /// writing them, so it breaks the gate (<see cref="SnapshotRunGate.Broken"/>), and no later turn runs anything.
        /// <paramref name="stop"/> is asked again once the turn comes, and a mutant stopped then, or after a broken
        /// gate, runs nothing (<c>Skipped</c>), as one stopped before its worker started.
        /// </para>
        /// </summary>
        public async Task<(bool Skipped, (string Uid, string? Detail)? Kill)> FailsFreshAsync(Mutant m, string[] uids,
            ColdBudget cold, SnapshotRunGate oneRun, Func<bool> stop)
        {
            const string why = "snapshot-survivor";
            var worker = await pool.SpawnAsync(m.Id, why, readyTimeoutMs: cold.HardKillMs, deadlineMs: cold.DeadlineMs);
            if (worker is null)
            {
                return (false, null);
            }

            await oneRun.Turn.WaitAsync(CancellationToken.None);
            try
            {
                if (oneRun.Broken)
                {
                    Interlocked.Increment(ref oneRun.Unsafe);
                    return (true, null);
                }

                if (stop())
                {
                    return (true, null);
                }

                var r = await RunOnAsync(worker, m.Id, uids, TracePhase, alone: why);
                return (false, r is { Failed: > 0, Cancelled: false, CarriedFrom: 0, GuardKill: false } k
                    && k.Detail?.Contains(nameof(MutationTimeoutException), StringComparison.Ordinal) != true
                    ? (k.KilledBy ?? uids[0], k.Detail)
                    : null);
            }
            finally
            {
                worker.Kill(why);
                // The kill is a signal: wait for the exit, so the next holder's tests start alone. A worker that
                // outlives it (stuck in the kernel, or the kill failed) could still write, so nothing runs after it.
                if (worker.ExitCodeWithin(10_000) is null)
                {
                    oneRun.Break();
                }

                oneRun.Turn.Release();
            }
        }

        /// <summary>One RUN of <paramref name="uids"/> on their own budgets, as the overload below.</summary>
        private Task<RunResult?> RunOnAsync(Worker worker, int mutantId, string[] uids, Activity? parent, int lane = 0,
            string? alone = null)
        {
            var tmo = budget.AdaptiveMs(uids);
            return RunOnAsync(worker, mutantId, tmo, budget.InactivityMs(uids), budget.EnvelopeCeiling(uids),
                budget.PerTestBudgets(uids, tmo), parent, lane, alone);
        }

        /// <summary>One RUN of <paramref name="tests"/> in <paramref name="worker"/> with <paramref name="mutantId"/>
        /// active (0: none), traced under <paramref name="parent"/>: its RES, or null when the worker gave none.</summary>
        private async Task<RunResult?> RunOnAsync(Worker worker, int mutantId, int tmo, int inact, int envelope,
            (string Uid, int BudgetMs)[] tests, Activity? parent, int lane = 0, string? alone = null)
        {
            var span = RunTrace.WarmRun(parent, mutantId, lane, worker);
            span?.SetTag("alone", alone);
            if (Spin is not null && lane > 0)
            {
                laneWorkers[lane] = worker;
            }
            RunResult? result = null;
            var sent = false;
            try
            {
                await worker.SendAsync(RunCommand.Format(mutantId, tmo, inact, envelope, tests, baseline.Skipped));
                sent = true;
                var line = worker.Prg
                    // The worker's budget counts only the time a test runs (#820), so the ceiling holds the suite's
                    // set-up as well.
                    ? await worker.ReadResRollingAsync($"RES {mutantId} ", budget.SetupMs + tmo + ResGraceMs,
                        inact + ResGraceMs)
                    : await worker.ReadUntilAsync($"RES {mutantId} ", tmo + ResGraceMs); // outer = budget + grace
                result = RunResult.Parse(line);
                CountRun(worker, mutantId, result is not null);
                return result;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // The worker died mid-flight (broken pipe on the RUN send, or its stdout closed) — a mutant that
                // crashed the host, or a host killed out from under us. Treated exactly like a non-response, so the
                // caller's null path decides, instead of an unhandled broken pipe aborting the whole sweep. Counted as
                // a no-answer run only once the read began: a failed send leaves the last run's idle flag behind.
                if (sent)
                {
                    CountRun(worker, mutantId, answered: false);
                }

                return null;
            }
            finally
            {
                if (span is not null && worker.Prg && sent)
                {
                    span.SetTag("started", worker.LastRunStarted);
                    span.SetTag("idle_ms", worker.LastRunIdleMs);
                }
                RunTrace.EndWarmRun(span, result);
            }
        }

        // A warm run's outcome for the systemic guard (#820): answered, or a no-answer run with no test running (its
        // last word idle, or none) or with one running. Only runs with a mutant active count: a control (mutant 0)
        // decides no verdict, so its answer must not vouch for mutant runs that all stalled in set-up.
        private void CountRun(Worker worker, int mutantId, bool answered)
        {
            if (mutantId == 0)
            {
                return;
            }

            if (answered)
            {
                Interlocked.Increment(ref RunsAnswered);
            }
            else if (worker.Prg && worker.LastRunEndedIdle)
            {
                Interlocked.Increment(ref SetupHardKills);
            }
            else
            {
                Interlocked.Increment(ref TestHardKills);
            }
        }

        /// <summary>The counters above as an immutable record — what the report reads, so it
        /// never holds the live scheduler.</summary>
        public SweepStats Stats() => new(WarmMs, TimeoutKilled, CrashKilled, Respawns, Requeued,
            UnderRanKilled, HardKills.ToList(), new Dictionary<int, int>(BudgetOf),
            new WarmRecycles(DriftRecycles, BurstRecycles, TimeoutRequeues), ColdConfirmations, WarmFirstRechecks,
            OffFlowRechecks, LanesMax, RunsAnswered, SetupHardKills, TestHardKills, AloneTally);

        /// <summary>The most lanes this sweep ran at once, and the fewest memory allowed once it was measured
        /// (0 when memory never held the sweep below its growth target).</summary>
        public int LanesMax, LanesHeldByMemory;
        // The largest a lane worker has grown, and the largest process of the run's own, both only ever
        // rising: a lane's size and a cold run's are what LaneSizing.Fits projects from.
        private long largestLaneBytes, largestProcessBytes;
        // Which starting lanes have published a size, by lane number: growth waits for every one still running.
        private bool[] laneMeasured = [];
        private volatile bool measureLanes;
        // A lane whose first worker never started: adding lanes then only repeats the failure.
        private volatile bool laneSpawnFailed;
        // Lanes above this number stop after their current mutant. Never below the starting count.
        private volatile int allowedLanes = int.MaxValue;

        public async Task RunAsync(int workers, LaneGrowth? growth = null)
        {
            LanesMax = workers;
            measureLanes = growth is not null && growth.Target > workers;
            var starting = Enumerable.Range(0, workers).Select(i => DriveAsync(i + 1)).ToList();
            var lanes = new List<Task>(starting);
            if (measureLanes)
            {
                allowedLanes = workers;
                laneMeasured = new bool[workers + 1];
                lanes.Add(GrowAsync(workers, growth!, starting));
            }

            using var stopWatching = new CancellationTokenSource();
            // Only where a lane has neighbours: one lane alone starves no one.
            var watching = Spin is { } spin && (workers > 1 || measureLanes)
                ? WatchSpinAsync(spin, stopWatching.Token)
                : Task.CompletedTask;
            try
            {
                await Task.WhenAll(lanes);
            }
            finally
            {
                await stopWatching.CancelAsync();
                await watching;
            }
            if (auditPass)
            {
                return;
            }

            if (CarriedRedecided > 0)
            {
                ui.Note(
                    $"  note      : {CarriedRedecided} kill(s) failed on an exception carried over from an earlier mutant in the same worker (a cached Lazy<T>, a faulted Task) and were re-decided in a fresh worker; {CarriedOverturned} of them survived there.");
            }
            if (SharedRedecided > 0)
            {
                ui.Note(
                    $"  note      : {SharedRedecided} kill(s) failed the same test with the same message as another mutant's kill, in another file or the same worker, and were re-decided in a fresh worker; {SharedOverturned} of them survived there"
                    + (SharedSuspects.IsEmpty
                        ? ""
                        : $", so {SharedSuspects.Count} earlier kill(s) with those failures are re-decided after the sweep")
                    + (sharedFailures.Stopped
                        ? $"; stopped after {SharedFailures<Mutant>.StopAfter} checks with none overturned (MUTATO_SHARED_FAILURES=0 turns the check off, =1 on for any host)."
                        : "."));
            }
        }

        /// <summary>Samples each lane's worker every <see cref="SpinWatch.SampleMs"/> while the sweep runs, for the
        /// timeouts beside a spin (#854). Says so once, the first time a lane spins.</summary>
        private async Task WatchSpinAsync(SpinWatch spin, CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(SpinWatch.SampleMs, stop);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                var at = sweepClock.Elapsed;
                foreach (var (lane, worker) in laneWorkers)
                {
                    var ticks = worker.MutantRate.Fresh(Environment.TickCount64, SpinWatch.SampleMs);
                    if (worker.Usage() is { } usage && spin.Sample(lane, worker, usage.Cpu, at, ticks) is { } cores
                        && Interlocked.Exchange(ref spinWarned, 1) == 0 && !auditPass)
                    {
                        ui.Note($"  ! lane {lane}: its worker kept {cores:F1} cores busy, past the {spin.ThresholdCores:F1} "
                            + $"this suite's own share allows, while mutant #{ticks!.Value.Mutant}'s own code ran "
                            + $"{ticks.Value.PerSecond / 1e6:F1} M times a second — a mutant that spins starves the other "
                            + "lanes, so their timeouts and hard kills beside it are read again alone.");
                    }
                }
            }
        }

        /// <summary>Counts <paramref name="m"/>'s read alone toward the re-score's stop (<see cref="AloneStreak"/>): a kill
        /// beside another lane's spin neither counts nor breaks the run.</summary>
        private void ReadAlone(Mutant m, bool confirmed)
        {
            if (aloneStreak.Read(confirmed, StreakExempt.Contains(m.Id)))
            {
                stopAlone = true;
            }
        }

        /// <summary>Whether another lane's worker spun the CPU in the <paramref name="took"/> up to now that
        /// <paramref name="lane"/>'s mutant ran (#854).</summary>
        private bool BesideSpin(int lane, TimeSpan took)
        {
            var now = sweepClock.Elapsed;
            return Spin?.BesideSpin(lane, now - took, now) == true;
        }

        /// <summary>Re-reads memory every second while the sweep runs, and moves the lane count toward
        /// <paramref name="growth"/>'s target: one more lane while one more fits beside the cold runs: the ones that
        /// skip the memory check, or as many as are running when that is more (LaneSizing.Fits), and fewer when the lanes or the cold runs have grown past it, by
        /// letting the highest lanes stop after their current mutant. One lane a second, because a lane keeps
        /// growing after it starts. Starts once every starting lane still running has published a size, so the largest lane is known.</summary>
        private async Task GrowAsync(int workers, LaneGrowth growth, IReadOnlyList<Task> starting)
        {
            // Every lane by its number, 1 to the target: the starting ones, then those added here. A number
            // whose lane has ended is free again, so the numbers stay within the count allowedLanes caps.
            var slots = new Task?[growth.Target + 1];
            for (var i = 0; i < starting.Count; i++)
            {
                slots[i + 1] = starting[i];
            }
            var fewest = growth.Target;
            var mostColdRuns = growth.ColdFreeRuns;
            try
            {
                // Only while a starting lane is still draining the queue: once they have all ended, early or
                // not, growth stops, as the sweep did before it could grow, rather than waiting on work that
                // nothing will take. A lane that couldn't start a worker stops it too.
                while (!abort.IsCancellationRequested && !queue.IsEmpty && !laneSpawnFailed
                    && starting.Any(t => !t.IsCompleted))
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), abort);
                    // One fast lane isn't enough: another may still be on a much larger first mutant.
                    if (Enumerable.Range(1, workers).Any(
                            n => !Volatile.Read(ref laneMeasured[n]) && !starting[n - 1].IsCompleted))
                    {
                        continue;
                    }

                    var lane = Interlocked.Read(ref largestLaneBytes);
                    var cold = Math.Max(Interlocked.Read(ref largestProcessBytes), pool.Cpu.LargestBytes());
                    Interlocked.Exchange(ref largestProcessBytes, cold);
                    var coldRuns = growth.ColdRuns;
                    mostColdRuns = Math.Max(mostColdRuns, coldRuns);
                    var fit = workers;
                    while (fit < growth.Target && LaneSizing.Fits(
                            fit + 1,
                            lane,
                            coldRuns,
                            cold,
                            growth.BudgetBytes))
                    {
                        fit++;
                    }

                    fewest = Math.Min(fewest, fit);
                    // Lanes still running, not lanes started: a lane that has ended frees its place.
                    var running = slots.Count(t => t is { IsCompleted: false });
                    var next = Math.Min(fit, running + 1);
                    // Never below the starting count: the lanes numbered up to it never stop for memory.
                    allowedLanes = Math.Max(workers, next);
                    if (next > running)
                    {
                        var free = Enumerable.Range(1, growth.Target).First(
                            n => slots[n] is null or { IsCompleted: true });
                        slots[free] = DriveAsync(free);
                        LanesMax = Math.Max(LanesMax, running + 1);
                    }
                }
            }
            catch (OperationCanceledException) { /* aborted: the lanes already running finish the story */ }

            measureLanes = false;
            await Task.WhenAll(slots.OfType<Task>());
            LanesHeldByMemory = fewest < growth.Target ? fewest : 0;
            ui.Note($"  lanes     : ran up to {LanesMax} warm lanes of {growth.Target}"
                + (LanesHeldByMemory > 0
                    ? $"; memory allowed as few as {LanesHeldByMemory} (largest lane {Interlocked.Read(ref largestLaneBytes) >> 20} MB, "
                        + $"up to {mostColdRuns} cold runs at {Interlocked.Read(ref largestProcessBytes) >> 20} MB, "
                        + $"budget {growth.BudgetBytes >> 20} MB)"
                    : ""));
        }

        /// <summary>What the lanes held before and after each mutant, and which classes grew them (#609).</summary>
        public LaneMemory Memory
        {
            get;
        } = new();

        /// <returns>What the worker holds now; null once it has exited.</returns>
        private long? MeasureLane(Worker worker, int lane)
        {
            if (worker.Usage() is not { } usage)
            {
                return null;
            }

            if (!measureLanes)
            {
                return usage.Bytes;
            }

            var seen = Interlocked.Read(ref largestLaneBytes);
            while (usage.PeakBytes > seen
                && Interlocked.CompareExchange(ref largestLaneBytes, usage.PeakBytes, seen) is var was && was != seen)
            {
                seen = was;
            }

            if (lane < laneMeasured.Length)
            {
                Volatile.Write(ref laneMeasured[lane], true);
            }

            return usage.Bytes;
        }

        /// <summary>Lanes whose worker was retired and whose replacement isn't up yet (#609): cold admission keeps
        /// their room until it is, since the killed worker has dropped out of its readings.</summary>
        private int lanesBetweenWorkers;

        /// <summary>Lanes that have started a worker, and those of them between a retired worker and its
        /// replacement: what cold admission reserves room for.</summary>
        public LaneCount Lanes => new(Volatile.Read(ref lanesStarted), Volatile.Read(ref lanesBetweenWorkers));

        /// <summary>One lane's time between a retired worker and its replacement.</summary>
        private sealed class LaneGap(WarmSweep sweep)
        {
            private int open;

            public void Open()
            {
                if (Interlocked.Exchange(ref open, 1) == 0)
                {
                    Interlocked.Increment(ref sweep.lanesBetweenWorkers);
                }
            }

            public void Close()
            {
                if (Interlocked.Exchange(ref open, 0) == 1)
                {
                    Interlocked.Decrement(ref sweep.lanesBetweenWorkers);
                }
            }
        }

        /// <summary>Retires <paramref name="worker"/> and starts its replacement: null when none started, or none was
        /// started because the run is aborting or, between mutants (not <paramref name="midMutant"/>), nothing is left
        /// to run. The sweep waits on every lane, so a worker started after the last mutant held its end for a whole
        /// worker start, the other lanes idle. The gap closes whether or not the replacement started, since a lane
        /// without one ends.</summary>
        /// <param name="ownFolder">The replacement decides something alone (a vet), so it gets a copy of the tests'
        /// folder no other process has run in even where lane workers share one (#880). A swap mid-mutant always does,
        /// as does every swap on a sweep that gives each mutant a fresh worker (<see cref="FreshWorkerEach"/>).
        /// </param>
        private async Task<Worker?> SwapWorkerAsync(Worker worker, string why, LaneGap gap, int lane, bool midMutant,
            bool ownFolder = false)
        {
            gap.Open();
            worker.Kill(why);
            if (abort.IsCancellationRequested || (!midMutant && queue.IsEmpty))
            {
                return null;
            }

            // Mid-mutant, the lane still shows the mutant it reruns.
            if (!midMutant && !auditPass)
            {
                ui.Respawn(lane);
            }

            try
            {
                var next = await pool.SpawnAsync(why: why,
                    lane: !midMutant && !ownFolder && !FreshWorkerEach(sweepKind));
                if (next is not null)
                {
                    Interlocked.Increment(ref Respawns);
                }

                return next;
            }
            finally
            {
                gap.Close();
            }
        }

        /// <summary>Leaves <paramref name="m"/> Pending for the cold phase, whose full-suite run decides it, and counts
        /// it in <paramref name="counter"/>. Recorded before the enqueue, so the only writer that can follow is that
        /// cold run, and a Ctrl-C leaves it unscored. A <paramref name="coldVerdict"/> is recorded in the history as
        /// cold (<see cref="KillRecheckCold"/>).</summary>
        private void DeferToCold(Mutant m, long elapsedMs, ref int counter, bool coldVerdict)
        {
            ledger.Record(m.Id, MutantStatus.Pending, elapsedMs);
            Interlocked.Increment(ref counter);
            if (coldVerdict)
            {
                KillRecheckCold.TryAdd(m.Id, 0);
            }

            if (!auditPass)
            {
                ui.ColdQueued(m);
            }

            coldQueue!.TryWrite(m);
        }

        private async Task DriveAsync(int lane)
        {
            var gap = new LaneGap(this);
            try
            {
                await DriveLaneAsync(lane, gap);
            }
            finally
            {
                // A lane that ends between workers (aborted, or nothing left to run) leaves no gap behind.
                gap.Close();
            }
        }

        private async Task DriveLaneAsync(int lane, LaneGap gap)
        {
            // A worker started for an empty queue only holds up the sweep's end: a lane added as the queue drained.
            if (queue.IsEmpty)
            {
                return;
            }

            // A sweep that reads each mutant where nothing ran before it starts its lanes in copies of their own too.
            var worker = await pool.SpawnAsync(why: sweepKind == SweepKind.Scoring ? "lane" : SweepTag,
                lane: !FreshWorkerEach(sweepKind));
            if (worker is null)
            {
                laneSpawnFailed = true;
                return;
            }

            Interlocked.Increment(ref lanesStarted);

            // One drift watch per WORKER PROCESS: what it accumulates is that process's
            // history, so every respawn — crash or recycle — starts a fresh one rather than
            // carrying a dead worker's observations into a live one.
            var drift = new DriftDetector();
            // The worker last read before a mutant: one not yet read is fresh, and says what a fresh lane holds (#643).
            Worker? lastSized = null;

            while (!abort.IsCancellationRequested && lane <= allowedLanes && !stopAlone && queue.TryDequeue(out var m))
            {
                var tmo = budget.AdaptiveMs(covTests[m.Id]);
                var inact = budget.InactivityMs(covTests[m.Id]);
                var envelope = budget.EnvelopeCeiling(covTests[m.Id]);
                // What a hang's deciding run is measured against (#612): the covering tests' own time, when the
                // coverage pass measured all of them. 0 (unknown) never counts a hang as far past it.
                var expectedMs = budget.TryPredictedMs(covTests[m.Id], out var predictedMs)
                    ? Math.Max(1, (long)Math.Round(predictedMs))
                    : 0;

                int? OverstayOverrun() => budget.TryOverstayOverrun(covTests[m.Id], tmo, out var o) ? o : null;

                BudgetOf[m.Id] = tmo;
                var mutantSpan = RunTrace.WarmMutant(
                    TracePhase,
                    m,
                    lane,
                    SweepTag,
                    tmo,
                    inact,
                    envelope,
                    covTests[m.Id].Length,
                    budget.PredictedMs(covTests[m.Id]));
                if (!auditPass)
                {
                    ui.WarmStarted(lane, m);
                }
                var t = Stopwatch.StartNew();
                var tests = budget.PerTestBudgets(covTests[m.Id], tmo);

                // The worker the mutant runs in, what it held before, and what right after its last run there
                // (#643): before any clean replay in it, and read again when the mutant moves to a fresh worker, so
                // the pair comes from one process and from the mutant's runs alone.
                Worker? sizedWorker = null;
                (long Bytes, long PeakBytes)? sizeBefore = null;
                (long Bytes, long PeakBytes)? sizeAfter = null;

                void ObserveMutant()
                {
                    if (!auditPass && sizeBefore is { } ran && sizeAfter is { } after)
                    {
                        Memory.Observe(m.Id, ran, after, classesOf(m));
                    }
                }

                // No RES (null) is hard-killed below, and the worker replaced.
                async Task<RunResult?> RunOnce()
                {
                    var result = await RunOnAsync(worker, m.Id, tmo, inact, envelope, tests, mutantSpan, lane);
                    if (!auditPass && result is { Failed: > 0, Cancelled: false, CarriedFrom: 0, KilledBy: { } by })
                    {
                        TallyKiller(m, by);
                    }

                    return result;
                }
                // The drift watch measures the DECIDING run, not the pair below: a re-check for
                // the passed-count gate doubles the wall without the worker having slowed at all.
                long lastRunAt = Stopwatch.GetTimestamp();

                // Passed-count gate (#110 / G-100): before trusting a would-be Survivor, the
                // covering tests must actually have run. A completed zero-failure run that
                // matched fewer tests than covered the mutant is re-run ONCE for a definitive
                // count — a transient drop then heals, while a persistent shortfall (real
                // test-id drift) is scored below, never a clean survivor.
                // A first-touch file read isn't re-run in its worker: the tests already ran there, and in an order-dependent
                // suite running them twice can fail with no mutant. Its under-run goes to a cold full-suite run instead.
                async Task<RunResult?> RunGated(bool retryUnderRun = true)
                {
                    var once = await RunOnce();
                    if (retryUnderRun && once is { } first && first.UnderRan(tests.Length))
                    {
                        Interlocked.Increment(ref Requeued);
                        // That first result is itself a completed-but-unmeasurable run, so it breaks
                        // any timeout burst before the re-check begins: this worker plainly still
                        // finishes work, and without this a re-check that times out could combine
                        // with timeouts from BEFORE the completed run and fire a false recycle.
                        drift.CompletedUnmeasurable();
                        lastRunAt = Stopwatch.GetTimestamp();
                        once = await RunOnce();
                    }

                    sizeAfter = ReferenceEquals(worker, sizedWorker) && worker!.Usage() is { } u
                        ? (u.Bytes, u.PeakBytes)
                        : null;
                    return once;
                }

                void SizeBefore()
                {
                    sizedWorker = worker;
                    sizeAfter = null;
                    // So the peak read after the mutant is the mutant's own, not the worker's over its life.
                    worker.ResetPeak();
                    sizeBefore = worker.Usage() is { } u ? (u.Bytes, u.PeakBytes) : null;
                    if (!auditPass && sizeBefore is { } fresh && !ReferenceEquals(worker, lastSized))
                    {
                        Memory.ObserveFresh(fresh.Bytes);
                    }

                    lastSized = worker;
                }

                // Retire this worker and carry on in a fresh one, where no earlier mutant has run.
                // False when there is no fresh one to carry on in, and the mutant stays unscored.
                // The mutant's reading in the worker it ran in is kept before that one goes (#643); the fresh one is
                // read again if it reruns the mutant, and not at all (runsMutant: false) if it only checks a test
                // with no mutant active.
                async Task<bool> MoveToFreshWorkerAsync(string why, bool runsMutant = true)
                {
                    if (ReferenceEquals(worker, sizedWorker))
                    {
                        ObserveMutant();
                    }

                    sizedWorker = null;
                    sizeBefore = sizeAfter = null;

                    worker = await SwapWorkerAsync(worker, why, gap, lane, midMutant: true);
                    if (worker is null)
                    {
                        ledger.Record(m.Id, MutantStatus.Pending, t.ElapsedMilliseconds);
                        mutantSpan?.Stop();
                        return false;
                    }

                    drift = new DriftDetector();
                    if (runsMutant)
                    {
                        SizeBefore();
                    }
                    else
                    {
                        lastSized = worker;
                    }

                    lastRunAt = Stopwatch.GetTimestamp();
                    return true;
                }

                // A shared-failure recheck, and the alone re-score (#858), decide each mutant where nothing has run
                // before it: a lane's first worker is, any later one is replaced first.
                if (FreshWorkerEach(sweepKind) && ReferenceEquals(worker, lastSized)
                    && !await MoveToFreshWorkerAsync(SweepTag))
                {
                    if (sweepKind == SweepKind.AloneRescore)
                    {
                        AloneNotStarted.TryAdd(m.Id, 0);
                    }

                    return;
                }

                // Nothing ran in this worker before this mutant: what its tests find cached, the mutant built (#569).
                bool ranFresh = !ReferenceEquals(worker, lastSized);
                SizeBefore();
                var res = await RunGated();

                // Carried-exception contamination: the run failed, and an exception it threw was
                // first thrown in an EARLIER run in this worker, usually another mutant's — a
                // cached failure, so the reading belongs to that run, not this one. Retire the worker (its cache is
                // poisoned for every later mutant too) and re-decide this mutant immediately in a
                // fresh one, where it is the first toucher. Not a requeue: the tail of the shared
                // queue lands on another warm lane, which has likely cached the same failure.
                int carriedFrom = 0;
                if (res is { } c && c.CarriedFrom > 0 && (c.Failed > 0 || c.Cancelled))
                {
                    carriedFrom = c.CarriedFrom;
                    Interlocked.Increment(ref CarriedRedecided);
                    if (!auditPass && Interlocked.Exchange(ref carriedWarned, 1) == 0)
                    {
                        ui.Note(
                            $"  ! lane {lane}: mutant #{m.Id} failed on an exception first thrown in an earlier run of mutant #{carriedFrom} — a failure cached in this worker. The worker is replaced and the mutant re-decided in the fresh one.");
                    }

                    if (!await MoveToFreshWorkerAsync("carried-exception"))
                    {
                        return;
                    }

                    res = await RunGated();
                    if (res is { } again && again.Failed == 0 && !again.Cancelled && !again.UnderRan(tests.Length))
                    {
                        Interlocked.Increment(ref CarriedOverturned);
                    }
                }
                // A warm-first mutant's kill only stands if it repeats in a fresh worker (#387). Its
                // alternative is a cold run that can answer for itself, so nothing forces us to keep
                // a reading an earlier mutant may have caused: on Kevlar 7 of 8 kills that didn't
                // reproduce between runs survived the real suite. Mutants here sit in pooled and
                // teardown state, where a lane's leftovers are likeliest to show. A hard-kill is
                // re-read too: its worker is gone either way, and only the cold run sits at 88 s.
                // ... unless the history saw this kill before, by the same test (#502): the verdict is Killed whichever
                // reading caused it, so a second one would only repeat what both runs observed.
                bool seenBefore = res is { Failed: > 0, Cancelled: false, KilledBy: { } by } && trustedKills.Contains(
                    m.Id)
                    && knownKillers.TryGetValue(m.Id, out var known) && Array.IndexOf(known, by) >= 0;
                if (seenBefore && (rereadKills.Contains(m.Id) || confirmCold.Contains(m.Id)))
                {
                    Interlocked.Increment(ref KillsTrusted);
                }
                bool offFlowRecheck = carriedFrom == 0 && rereadKills.Contains(m.Id) && !seenBefore
                    && !abort.IsCancellationRequested && res is not { Failed: 0, Cancelled: false };
                bool warmFirstRecheck = carriedFrom == 0 && confirmCold.Contains(m.Id) && !typeInitFirst.Contains(m.Id)
                    && !seenBefore
                    && !abort.IsCancellationRequested && res is not { Failed: 0, Cancelled: false };
                // A kill of a mutant last run saw survive repeats in a fresh worker too (#519): a lane's leftovers
                // can fail whichever test runs next, and recorded, such a kill flips the mutant.
                bool survivorRecheck = carriedFrom == 0 && !warmFirstRecheck && !offFlowRecheck
                    && survivedLastRun.Contains(m.Id) && !abort.IsCancellationRequested
                    && res is not { Failed: 0, Cancelled: false };
                if (survivorRecheck)
                {
                    Interlocked.Increment(ref SurvivorRechecks);
                    if (!await MoveToFreshWorkerAsync("survivor-recheck"))
                    {
                        return;
                    }

                    res = await RunGated();
                    if (res is { Failed: 0, Cancelled: false })
                    {
                        Interlocked.Increment(ref SurvivorKillsOverturned);
                    }
                }
                // A survivor of a mutant last run saw killed, under the same code and tests, repeats in a fresh worker
                // (#611): a cache an earlier mutant filled in this worker can hide what the mutant changes, which a
                // second unmutated pass doesn't always see (which test fills it first moves between runs).
                bool killRecheck = carriedFrom == 0 && !confirmCold.Contains(m.Id) && killedLastRun.Contains(m.Id)
                    && !abort.IsCancellationRequested && res is { Failed: 0, Cancelled: false } survived
                    && !survived.UnderRan(tests.Length);
                // A survivor whose own mutation point didn't run while it was active (#569), in any of its passing tests or
                // in some of them: its covering tests reached it in the coverage pass, but this worker holds what that code
                // builds (a pattern cache, a table filled on first use) from an earlier mutant's run, so those passes tested
                // nothing. It is read again in a fresh worker, where the mutant is active before anything is cached, and a
                // kill there is vetted as a kill recheck's is. The first-touch scan finds code that runs only once per
                // process; this finds what it can't: a cache keyed on input, which other tests keep reaching (NodaTime's
                // pattern cache), and a suite the scan stands down on. The first-touch mutants it left warm over its budget
                // are left out: they're already out of the score as unverified, and a fresh read decides few of them,
                // since their covering tests are whichever filled the cache first (Scriban on a quiet box: 181 reads,
                // 19% of lane time, 6 kills); #701 decides them.
                bool unreachedSurvivor = !killRecheck && sweepKind == SweepKind.Scoring && !FirstTouchLeftWarm.Contains(
                    m.Id)
                    && carriedFrom == 0 && !confirmCold.Contains(m.Id) && !ranFresh && !abort.IsCancellationRequested
                    && res is { Failed: 0, Cancelled: false } untested && !untested.UnderRan(tests.Length)
                    && untested.Reach.UnreachedTests != 0;
                bool unreachedRecheck = unreachedSurvivor && UnreachedRecheckOn;
                // The same survivor, its point not run in any of its tests, read first in a fresh worker (#855): that was
                // the fresh read, and nothing was cached to answer for the point, so a cold full-suite run decides it.
                bool unreachedFirstFresh = !killRecheck && UnreachedRecheckOn && sweepKind == SweepKind.Scoring
                    && !FirstTouchLeftWarm.Contains(m.Id) && carriedFrom == 0 && !confirmCold.Contains(m.Id) && ranFresh
                    && !abort.IsCancellationRequested && res is { Failed: 0, Cancelled: false } firstRead
                    && !firstRead.UnderRan(tests.Length) && firstRead.Reach.NeverRan;
                if (unreachedSurvivor && !UnreachedRecheckOn)
                {
                    Unread.TryAdd(m.Id, 0);
                }
                if (unreachedRecheck)
                {
                    Interlocked.Increment(ref UnreachedRechecks);
                    if (res!.Value.Reach.NeverRan)
                    {
                        Interlocked.Increment(ref UnreachedNever);
                    }

                    killRecheck = true;
                }

                // A survivor among the first-touch mutants the scan left warm over its reroute budget (#701): the warm
                // worker held what its code builds before it was active, so its pass tested nothing. It is read again in
                // a fresh worker, where the mutant is active before anything is cached, with every test covering a
                // warm mutant in its source file: its own covering tests are whichever filled the cache first, seldom
                // the one that would see it. A kill there is vetted as a kill recheck's is. A survivor stays unverified:
                // a suite whose tests depend on what ran before them (Humanizer's inflection rules) passes a subset in a
                // fresh worker that the whole suite would fail. Measured against an all-cold run (#701): Scriban 40 of
                // 46 kills, Fluid all, Humanizer 215 of 457, with no false kill. A first-touch survivor the history saw
                // killed is read again already (killedLastRun), and with the same tests, since its killer may be one
                // only the file's tests hold.
                bool firstTouchSurvivor = sweepKind == SweepKind.Scoring && FirstTouchReadOn
                    && FirstTouchLeftWarm.Contains(m.Id) && carriedFrom == 0 && !confirmCold.Contains(m.Id)
                    && !abort.IsCancellationRequested && res is { Failed: 0, Cancelled: false } leftWarm
                    && !leftWarm.UnderRan(tests.Length);
                var fileSet = firstTouchSurvivor ? FileTests(m) : [];
                // A mutant already decided in a fresh worker gains nothing from the same tests there again, in the same
                // order (an order-dependent suite can tell two orders apart).
                bool firstTouchRead = firstTouchSurvivor && !killRecheck
                    && (!ranFresh || !fileSet.SequenceEqual(covTests[m.Id], StringComparer.Ordinal));
                bool fileRead = firstTouchRead || (firstTouchSurvivor && killRecheck);
                // Off, or the run aborting before the read: the survivor is kept out of the history, so a later run reads
                // it rather than reusing a pass that tested nothing.
                if ((!FirstTouchReadOn || abort.IsCancellationRequested) && sweepKind == SweepKind.Scoring && !killRecheck
                    && FirstTouchLeftWarm.Contains(m.Id) && carriedFrom == 0 && !confirmCold.Contains(m.Id)
                    && res is { Failed: 0, Cancelled: false } unread && !unread.UnderRan(tests.Length))
                {
                    Unread.TryAdd(m.Id, 0);
                }
                var (warmTests, warmTmo) = (tests, tmo);
                // The tests the mutant's last run ran, for the drift watch's prediction.
                var ranUids = covTests[m.Id];
                if (fileRead)
                {
                    if (firstTouchRead)
                    {
                        Interlocked.Increment(ref FirstTouchReads);
                    }
                    if (fileSet.Length > tests.Length)
                    {
                        Interlocked.Increment(ref FirstTouchReadsWidened);
                    }
                    // The file's order for every file read, so its control (below) runs the same tests in the same order.
                    tmo = budget.AdaptiveMs(fileSet);
                    inact = budget.InactivityMs(fileSet);
                    envelope = budget.EnvelopeCeiling(fileSet);
                    expectedMs = budget.TryPredictedMs(fileSet, out var fileMs)
                        ? Math.Max(1, (long)Math.Round(fileMs))
                        : 0;
                    tests = budget.PerTestBudgets(fileSet, tmo);
                    ranUids = fileSet;
                    mutantSpan?.SetTag("first_touch_read", tests.Length);
                    killRecheck = true;
                }

                // The warm pass a file read starts from, which stands again if the read's tests fail with no mutant active.
                var warmPass = res;
                bool fileReadVoided = false, fileControlClean = false;
                if (killRecheck)
                {
                    if (!unreachedRecheck && !firstTouchRead)
                    {
                        Interlocked.Increment(ref KillRechecks);
                    }

                    if (!await MoveToFreshWorkerAsync(firstTouchRead ? "first-touch-read"
                            : unreachedRecheck ? "unreached-recheck" : "kill-recheck"))
                    {
                        return;
                    }

                    res = await RunGated(retryUnderRun: !fileRead);
                    if ((unreachedRecheck || firstTouchRead) && res is
                        {
                            Failed: 0,
                            Cancelled: false,
                            Reach.NeverRan: true
                        })
                    {
                        Interlocked.Increment(ref firstTouchRead ? ref FirstTouchReadNever : ref UnreachedFreshNever);
                    }
                }
                if (warmFirstRecheck || offFlowRecheck)
                {
                    if (warmFirstRecheck)
                    {
                        Interlocked.Increment(ref WarmFirstRechecks);
                    }
                    else
                    {
                        Interlocked.Increment(ref OffFlowRechecks);
                    }

                    if (!await MoveToFreshWorkerAsync(warmFirstRecheck ? "warm-first-recheck" : "off-flow-recheck"))
                    {
                        return;
                    }

                    res = await RunGated();
                }
                // Clean replay (#568): the kill's failing test runs again in this worker with no mutant active. A pass
                // means the test needed the mutant to fail. A failure on a first warm reading means something this
                // worker holds fails it whatever the mutant does, usually an object an earlier mutant was active
                // while it was built and cached, which then fails every later mutant's run of that test (Scriban's
                // builtins, Pidgin's example parsers). Neither the message nor the killer tells such a kill apart, and
                // only a run with no mutant does, so the worker is replaced and the mutant re-decided in a fresh one.
                // A kill decided in a fresh worker stands either way, but a failed replay means the mutant poisoned
                // that worker itself, so it is replaced before the next mutant runs in it.
                bool cleanReplayed = false, replaySkippedTrusted = false, replayPassed = false, cleanReplayToCold = false;
                string? poisonedBy = null;
                if (CleanReplayOn && sweepKind == SweepKind.Scoring && !abort.IsCancellationRequested
                    && res is { Failed: > 0, Cancelled: false, GuardKill: false, KilledBy: { } killer }
                    && replayable.GetValueOrDefault(killer, true))
                {
                    bool decidedFresh = carriedFrom > 0 || warmFirstRecheck || offFlowRecheck || survivorRecheck
                        || killRecheck;
                    if (!decidedFresh && (seenBefore || (replayTrusted.Contains(m.Id)
                            && knownKillers.TryGetValue(m.Id, out var knownBy) && Array.IndexOf(knownBy, killer) >= 0)))
                    {
                        // The history saw this kill by this test last run, under the same code, tests and engine. A
                        // seenBefore kill is counted in KillsTrusted already.
                        if (!seenBefore)
                        {
                            Interlocked.Increment(ref CleanReplaysTrusted);
                            replaySkippedTrusted = true;
                        }
                    }
                    else if (await ReplayCleanAsync(killer))
                    {
                        replayPassed = true;
                    }
                    else
                    {
                        if (decidedFresh)
                        {
                            Interlocked.Increment(ref CleanReplayRecycles);
                            poisonedBy = killer;
                        }
                        else
                        {
                            Interlocked.Increment(ref CleanReplayFails);
                            cleanReplayed = true;
                            if (!await MoveToFreshWorkerAsync("clean-replay-failed"))
                            {
                                return;
                            }

                            res = await RunGated();
                            if (res is { Failed: 0, Cancelled: false } && !res.Value.UnderRan(tests.Length))
                            {
                                // Every covering test passed here, yet the warm worker held something that failed the
                                // killer with no mutant active. Usually an earlier mutant built it, and the fresh pass
                                // says so. But the mutant can build it too, a little on every run of its code, as
                                // Handlebars' pooled dictionary that is never cleared does (#683): the damage shows only
                                // in tests that run after enough of it, which the covering tests alone may not be (the
                                // baseline reaches that code once in ten returns, so the tests it breaks don't cover
                                // it). Only the whole suite tells the two apart, so a cold full-suite run decides, as it
                                // does a fresh read's unvouched kill (#611).
                                if (coldQueue is not null && !auditPass && !abort.IsCancellationRequested)
                                {
                                    cleanReplayToCold = true;
                                }
                                else
                                {
                                    Interlocked.Increment(ref CleanReplayOverturned);
                                }
                            }
                            else if (res is { Failed: > 0, Cancelled: false, GuardKill: false, KilledBy: { } again }
                                && !abort.IsCancellationRequested)
                            {
                                // Killed again where nothing ran before it. Replay once more: a failure now is this
                                // mutant's own doing, and the worker goes before the next mutant inherits it.
                                if (replayable.GetValueOrDefault(again, true) && !await ReplayCleanAsync(again))
                                {
                                    Interlocked.Increment(ref CleanReplayRecycles);
                                    poisonedBy = again;
                                }
                            }
                        }
                    }
                }

                // A failure another mutant's kill already had word for word (#647): the same test, the same whole
                // message, from another file or this worker. Usually the test covers both and fails alike, but on Pidgin
                // it was a line from an earlier run's teardown in the same worker, written into a console a test was
                // capturing, which neither the carried-exception watch nor the clean replay sees. So such a kill is
                // re-decided in a fresh worker, and the fresh reading says whether the failure can be trusted
                // (SharedFailures). Fresh readings vouch for theirs; a kill the history trusts, or one decided fresh, is
                // not re-decided. MUTATO_SHARED_FAILURES=0 turns it off.
                bool sharedRedecided = false;
                if (SharedFailuresOn && sweepKind == SweepKind.Scoring
                    && m.Source?.File is { } sharedFile
                    && res is
                    {
                        Failed: > 0,
                        Cancelled: false,
                        GuardKill: false,
                        KilledBy: { } sharedKiller,
                        MessageHash: { } sharedHash
                    })
                {
                    var firstReading = !killRecheck && !seenBefore && !replaySkippedTrusted && poisonedBy is null;
                    // Not a survivor's fresh read (#611): its kill has a vet of its own to pass.
                    if (abort.IsCancellationRequested)
                    {
                        // No fresh worker on the way out. A kill with a failure already in doubt goes with the ones
                        // handed back, which the run withdraws, so it is left unscored rather than Killed.
                        if (firstReading && carriedFrom == 0 && !warmFirstRecheck && !offFlowRecheck && !survivorRecheck
                            && !cleanReplayed
                            && sharedFailures.TakeOnAbort(sharedKiller, sharedHash, m, sharedFile, worker.TraceId))
                        {
                            SharedSuspects.Add(m);
                        }
                    }
                    else if (carriedFrom > 0 || warmFirstRecheck || offFlowRecheck || survivorRecheck || cleanReplayed)
                    {
                        sharedFailures.Vouch(sharedKiller, sharedHash);
                    }
                    else if (firstReading && sharedFailures.Redecide(
                            sharedKiller,
                            sharedHash,
                            m,
                            sharedFile,
                            worker.TraceId))
                    {
                        Interlocked.Increment(ref SharedRedecided);
                        sharedRedecided = true;
                        if (!await MoveToFreshWorkerAsync("shared-failure"))
                        {
                            return;
                        }

                        res = await RunGated();
                        if (res is { Failed: 0, Cancelled: false } passed && !passed.UnderRan(tests.Length))
                        {
                            Interlocked.Increment(ref SharedOverturned);
                            foreach (var taken in sharedFailures.Overturned(sharedKiller, sharedHash))
                            {
                                SharedSuspects.Add(taken);
                            }
                        }
                        else if (res is
                            {
                                Failed: > 0,
                                Cancelled: false,
                                KilledBy: { } freshKiller,
                                MessageHash: { } freshHash
                            }
                            && freshKiller == sharedKiller && freshHash == sharedHash)
                        {
                            sharedFailures.Vouch(sharedKiller, sharedHash);
                        }

                        // As for any kill decided in a fresh worker: the kill stands, but a replay of its test that
                        // fails with no mutant active means the mutant poisoned this worker, which goes before the next
                        // mutant inherits it.
                        if (CleanReplayOn && !abort.IsCancellationRequested
                            && res is { Failed: > 0, Cancelled: false, GuardKill: false, KilledBy: { } freshFailed }
                            && replayable.GetValueOrDefault(freshFailed, true) && !await ReplayCleanAsync(freshFailed))
                        {
                            Interlocked.Increment(ref CleanReplayRecycles);
                            poisonedBy ??= freshFailed;
                        }
                    }
                }

                // The fresh read of a survivor (#611) is the one fresh reading that turns a warm pass into a kill, so its
                // kill stands only with a run that shows the test needed the mutant. A clean replay that passed in this
                // worker shows it. One that failed, or didn't run, can't: the mutant may have built a cache in this worker
                // (the first-touch case the read exists for), or the test may fail alone in a fresh worker whatever runs
                // (it needs a sibling's setup). The clean-replay vet tells them apart, and decides the kill here rather
                // than after it: the test alone, twice, in a new worker with no mutant active, once per test per run. A
                // test that fails there leaves the mutant to a cold full-suite run.
                // Anything else the read ends in after a warm pass (a failure no test is named for, a timeout, an
                // under-run, no answer at all) has no test to check, so it can't stand as a kill either.
                var freshEnd = killRecheck
                    ? RunHistory.FreshRead(res is not null, res?.Failed ?? 0, res?.Cancelled ?? false,
                        res is { } read && read.UnderRan(tests.Length), res?.KilledBy is not null)
                    : FreshReadEnd.Passed;
                bool killRecheckToCold = killRecheck && coldQueue is not null && !abort.IsCancellationRequested
                    && freshEnd == FreshReadEnd.Unvouched;
                // An unreached survivor (#569) whose point didn't run in the fresh worker either (#855): no cache explains
                // that, so its covering tests are the wrong ones, and passing them again tested nothing. The coverage
                // pass credited the point to them, but it ran under another test, or only after one: a host that
                // reported test boundaries late (NUnit3TestAdapter 3.10 charged a test's hits to the one before it), or
                // a test that reaches the code only when another ran first. Only the whole suite runs what reached it.
                bool unreachedFreshToCold = coldQueue is not null && !abort.IsCancellationRequested
                    && (unreachedFirstFresh
                        || (unreachedRecheck && freshEnd == FreshReadEnd.Passed && res is { Reach.NeverRan: true }));
                killRecheckToCold |= unreachedFreshToCold;
                if (killRecheck && coldQueue is not null && !abort.IsCancellationRequested
                    && freshEnd == FreshReadEnd.NamedKill && res is { KilledBy: { } recheckKiller }
                    && (!replayPassed || KillRecheckControlFails))
                {
                    if (!replayable.TryGetValue(recheckKiller, out var passesAlone))
                    {
                        if (!await MoveToFreshWorkerAsync("kill-recheck-control", runsMutant: false))
                        {
                            return;
                        }

                        var ok = await ReplaysCleanTwiceAsync(worker, recheckKiller, mutantSpan);
                        if (ok is { } vetted && replayable.TryAdd(recheckKiller, vetted) && !vetted)
                        {
                            Interlocked.Increment(ref CleanReplayUnreplayable);
                        }
                        passesAlone = ok == true;
                        // Those runs built what the test caches with no mutant active: the worker goes before the next
                        // mutant finds it built.
                        poisonedBy ??= recheckKiller;
                    }
                    killRecheckToCold = KillRecheckControlFails
                        || !RunHistory.KillRecheckStands(replayPassed, passesAlone);
                }
                // A file read's tests aren't the suite's: one can fail after another whatever the mutant does, where a test
                // the read left out would have reset what the first left behind (Humanizer's Vocabularies tests, in some
                // orders of equal-time tests). Neither a clean replay nor the test passing alone rules that out, so the
                // file's tests also run once, in the read's order, in a worker of their own with no mutant active. A
                // failure there voids the read: the warm pass stands, unverified, as it would without the read, rather
                // than sending every mutant of the file to a cold run (Humanizer: 153 of them, +45% wall).
                if (killRecheck && !killRecheckToCold && fileRead && !abort.IsCancellationRequested
                    && freshEnd == FreshReadEnd.NamedKill)
                {
                    var controlStart = Stopwatch.GetTimestamp();
                    var clean = await fileSetClean.GetOrAdd(
                            FileOf(m),
                            _ => new(() => FileRunsCleanAsync(fileSet, mutantSpan)))
                        .Value;
                    // The drift watch times the deciding run alone, as it does past a clean replay.
                    lastRunAt += Stopwatch.GetTimestamp() - controlStart;
                    mutantSpan?.SetTag("first_touch_read_control", clean);
                    fileControlClean = clean;
                    if (!clean)
                    {
                        Interlocked.Increment(ref FirstTouchReadsVoided);
                        (res, tests, tmo) = (warmPass, warmTests, warmTmo);
                        fileReadVoided = true;
                        // The warm pass tested nothing, and a survivor is reused on sight: the next run reads it again.
                        Unread.TryAdd(m.Id, 0);
                    }
                }
                // The run is aborting before a fresh read's failure was vetted: nothing vouches for the kill and no cold
                // run will decide it, so it is left unscored rather than Killed (below, once its path is named).
                bool freshUnvetted = killRecheck && !killRecheckToCold && freshEnd != FreshReadEnd.Passed
                    && abort.IsCancellationRequested
                    && !(freshEnd == FreshReadEnd.NamedKill
                        && RunHistory.KillStandsOnAbort(
                            replayPassed,
                            KillRecheckControlFails,
                            fileRead,
                            fileControlClean));
                if (killRecheck && !killRecheckToCold && !freshUnvetted && res is { } freshRead
                    && (freshRead.Failed > 0 || freshRead.Cancelled))
                {
                    // A file read's kill rests on tests the covering key the history keeps it under doesn't hold: the
                    // killer, or a sibling that set up what the killer read. An edit to one would leave a reused kill
                    // standing, so the history records the kill without its test, and the next run reads it again.
                    if (fileRead)
                    {
                        UnnamedKills.TryAdd(m.Id, 0);
                    }
                    Interlocked.Increment(ref firstTouchRead ? ref FirstTouchReadKills
                        : ref unreachedRecheck ? ref UnreachedOverturned : ref KillRechecksOverturned);
                }

                // The failing test alone, with no mutant active, in this worker: true when it passed there.
                async Task<bool> ReplayCleanAsync(string killer)
                {
                    Interlocked.Increment(ref CleanReplays);
                    var replayStart = Stopwatch.GetTimestamp();
                    var one = tests.Where(x => x.Uid == killer).Take(1).ToArray();
                    if (one.Length == 0)
                    {
                        one = [(killer, tmo)];
                    }

                    var clean = await RunOnAsync(
                        worker,
                        0,
                        tmo,
                        inact,
                        envelope,
                        one,
                        mutantSpan,
                        alone: "clean-replay");
                    Interlocked.Add(ref CleanReplayMs, (long)Stopwatch.GetElapsedTime(replayStart).TotalMilliseconds);
                    // The drift watch times the deciding run alone: a replay after it isn't the worker slowing.
                    lastRunAt += Stopwatch.GetTimestamp() - replayStart;

                    return clean is { Failed: 0, Cancelled: false } replayed
                        && !replayed.UnderRan(1);
                }

                t.Stop();
                long lastRunMs = (long)Stopwatch.GetElapsedTime(lastRunAt).TotalMilliseconds;
                // Which path decided this verdict, for the report's statusReason (#467): a mutant
                // re-scored after a withdrawn timeout must say so, or a squeeze reads as a plain run.
                var path = cleanReplayed
                    ? "fresh worker, re-decided after its failing test failed again with no mutant active"
                    : sharedRedecided || sweepKind == SweepKind.SharedFailureRecheck
                        ? "fresh worker, re-decided after failing word for word as another mutant's kill did"
                        : carriedFrom > 0
                            ? $"fresh worker, re-decided after a failure carried over from an earlier run of mutant #{carriedFrom}"
                            : warmFirstRecheck
                                ? "fresh worker, a warm-first kill read a second time"
                                : offFlowRecheck
                                    ? "fresh worker, a kill hit off its test's flow read a second time"
                                    : survivorRecheck
                                        ? "fresh worker, a kill of last run's survivor read a second time"
                                        : fileReadVoided
                                            ? "warm lane, a first-touch survivor left warm whose file read failed with no mutant active too"
                                            : firstTouchRead
                                                ? "fresh worker, a first-touch survivor left warm read a second time with its file's tests"
                                                : unreachedRecheck
                                                    ? "fresh worker, a survivor whose own code didn't run in its warm run read a second time"
                                                    : killRecheck
                                                        ? "fresh worker, a survivor of last run's kill read a second time"
                                                        : seenBefore || replaySkippedTrusted
                                                            ? "warm lane, the kill the run history saw last run, by the same test"
                                                            : requeuedOnce.ContainsKey(m.Id)
                                                                ? "warm lane, re-scored after a cooperative timeout"
                                                                : sweepKind == SweepKind.SnapshotRecheck
                                                                    ? "warm lane, re-decided alone after failing on a snapshot file"
                                                                    : sweepKind == SweepKind.AloneRescore
                                                                        ? "warm lane, re-scored alone after a timeout kill "
                                                                        + "beside other lanes or before any test started"
                                                                        : "warm lane";

                void TraceVerdict(
                    MutantStatus verdict,
                    string decision,
                    int passed,
                    int failed,
                    bool requeued = false) =>
                    RunTrace.WarmVerdict(
                        mutantSpan,
                        verdict,
                        decision,
                        passed,
                        failed,
                        t.ElapsedMilliseconds,
                        path,
                        requeued);

                if (freshUnvetted)
                {
                    ledger.Record(m.Id, MutantStatus.Pending, t.ElapsedMilliseconds);
                    TraceVerdict(MutantStatus.Pending, "kill-recheck-aborted", 0, 0);
                    continue;
                }

                if (res is not { } r)
                {
                    if (abort.IsCancellationRequested)
                    {
                        // The run is aborting — a terminal-delivered Ctrl-C SIGINTs the whole
                        // process group, so the worker's death is the abort, not the mutant.
                        // Leave it Pending (unscored), don't respawn.
                        ledger.Record(m.Id, MutantStatus.Pending, t.ElapsedMilliseconds);
                        mutantSpan?.Stop();
                        worker.Kill("abort");
                        return;
                    }

                    if (killRecheckToCold)
                    {
                        // The fresh read of last run's kill answered nothing: no test vouches for a kill, so the cold
                        // full-suite run decides (#611).
                        TraceVerdict(MutantStatus.Pending, "kill-recheck-unvouched", 0, 0);
                        DeferToCold(m, t.ElapsedMilliseconds,
                            ref firstTouchRead ? ref FirstTouchReadToCold
                                : ref unreachedRecheck ? ref UnreachedToCold : ref KillRechecksToCold,
                            coldVerdict: true);
                        if (!auditPass)
                        {
                            ui.WarmFinished(lane, m, MutantStatus.Pending, coopTimeout: false, hardKill: true);
                        }
                    }
                    else
                    {
                        // truly stuck past cancellation -> killed; hard-kill + respawn.
                        var exitCode = worker.ExitCodeWithin(CrashExitWaitMs);
                        var ranMs = worker.Prg ? Math.Max(0, lastRunMs - worker.LastRunIdleMs) : lastRunMs;
                        // A run killed with no test running is measured by nothing (#820): it was stuck in the suite's
                        // set-up or teardown, which no budget counts, so the history can't reuse it as a hang. One
                        // killed in a test is measured by the time its tests ran, as the worker's budget is.
                        var overrun = worker.Prg && worker.LastRunEndedIdle && exitCode is null
                            ? 0
                            : HardKillOverrun(exitCode, worker.Prg, ranMs, tmo, inact,
                                expectedMs, budget.TrySlowestMs(covTests[m.Id], out var slowestMs) ? slowestMs : null,
                                OverstayOverrun());
                        var noTest = worker.Prg && !worker.LastRunStarted;
                        var killed = new Verdict(MutantStatus.Killed, t.ElapsedMilliseconds, "hard-killed past its budget",
                            // No RES at all: which of crash, silence or budget ended it, as the overrun reads it (#857).
                            Reason: $"{path}: hard-killed — the worker returned no verdict: "
                                + HardKillCause(exitCode, worker.Prg, worker.LastRunEndedIdle, ranMs, tmo, inact,
                                    ResGraceMs),
                            Overrun: overrun);
                        // What a busy machine had to slow the run by to end it so (#858): the overstaying test's own
                        // margin when the worker named it, the run's otherwise.
                        var margin = exitCode == WarmHostLoop.OverstayExitCode && worker.LastRunOverstayed is { } named
                            && budget.TryOverstayOverrunOf(named, tmo, out var own)
                            ? own
                            : overrun;
                        var spun = BesideSpin(lane, t.Elapsed);
                        if (sweepKind == SweepKind.Scoring && !confirmCold.Contains(m.Id)
                            && AloneRescore.HoldsHardKill(
                                exitCode,
                                worker.Prg,
                                worker.LastRunStarted,
                                LanesMax > 1,
                                spun))
                        {
                            // No verdict yet: read again alone once the sweep is over, which decides it.
                            ledger.Record(m.Id, MutantStatus.Pending, t.ElapsedMilliseconds);
                            HeldForAlone[m.Id] = new HeldKill(m, envelope, noTest, margin, killed, Hard: true, spun);
                            TraceVerdict(MutantStatus.Pending, "held-for-alone", 0, 0);
                            if (!auditPass)
                            {
                                ui.WarmFinished(lane, m, MutantStatus.Pending, coopTimeout: false, hardKill: true);
                            }
                        }
                        else if (sweepKind == SweepKind.AloneRescore
                            && AloneRescore.NoTestAlone(exitCode, worker.Prg, worker.LastRunStarted))
                        {
                            // Alone too, no test of its own started: nothing ran that could decide it, so it stays
                            // unscored (#858). Not a crash of the worker's own, which is the mutant's doing.
                            ledger.Record(m.Id, MutantStatus.Pending, t.ElapsedMilliseconds,
                                reason: $"{path}: hard-killed before any of its tests started, beside other lanes and "
                                + "again alone; no test ran, so it is unscored");
                            Interlocked.Increment(ref NoTestTwice);
                            ReadAlone(m, confirmed: false);
                            TraceVerdict(MutantStatus.Pending, "no-test-twice", 0, 0);
                        }
                        else
                        {
                            ledger.Record(m.Id, killed.Status, killed.Millis, killed.InferredReason, reason: killed.Reason,
                                overrun: killed.Overrun);
                            if (sweepKind == SweepKind.AloneRescore)
                            {
                                // Hung again, or the worker crashed on its own: counted apart, and either confirms the
                                // kill (#854).
                                Interlocked.Increment(
                                    ref AloneRescore.IsHang(exitCode) ? ref AloneHung : ref AloneCrashed);
                                ReadAlone(m, confirmed: true);
                            }
                            Interlocked.Increment(ref CrashKilled);
                            TraceVerdict(MutantStatus.Killed, "hard-kill", 0, 0);
                            HardKills.Add((m, envelope));
                            if (!auditPass)
                            {
                                ui.WarmFinished(lane, m, MutantStatus.Killed, coopTimeout: false, hardKill: true);
                            }
                        }
                    }
                    worker = await SwapWorkerAsync(worker, "hard-kill", gap, lane, midMutant: false);
                    if (worker is null)
                    {
                        return;
                    }

                    drift = new DriftDetector();
                    continue;
                }
                Interlocked.Add(ref WarmMs, t.ElapsedMilliseconds);
                // A kill a deadline guard ended, not an assertion: a timeout by another name (#854).
                var deadlineKill = IsGuardKill(r) || r is { Cancelled: false, Failed: > 0 }
                    && r.Detail?.Contains(nameof(MutationTimeoutException), StringComparison.Ordinal) == true;
                // Alone, an answer with no test of the mutant's own run is no verdict, as a hard kill before one is
                // (#858): left unscored, never the under-run's or the timeout's Killed.
                bool noTestAlone = sweepKind == SweepKind.AloneRescore
                    && AloneRescore.AnsweredNoTest(r, worker.Prg, worker.LastRunStarted);
                // Alone, a cooperative timeout in a test or a deadline guard's kill is hung again (#858, #854). Whether
                // the read confirmed the kill is counted once its verdict is known, below.
                if (sweepKind == SweepKind.AloneRescore && (r.Cancelled || deadlineKill) && !noTestAlone)
                {
                    Interlocked.Increment(ref AloneHung);
                }
                if (r.Cancelled && !killRecheckToCold && !noTestAlone) // cooperative timeout (worker still alive); a fresh read's goes cold
                {
                    Interlocked.Increment(ref TimeoutKilled);
                }

                MutantStatus status;
                if (confirmCold.Contains(m.Id) && !r.Cancelled && r.Failed == 0)
                {
                    // Not a survivor yet: the context outside any test hasn't been replayed. Nor
                    // does an under-run earn the conservative kill below, when a run that can
                    // observe the answer is on offer. Pending until the cold run decides, so a
                    // Ctrl-C leaves it unscored.
                    status = MutantStatus.Pending;
                    TraceVerdict(status, "warm-first", r.Passed, r.Failed);
                    DeferToCold(m, t.ElapsedMilliseconds, ref ColdConfirmations, coldVerdict: false);
                }
                else if (killRecheckToCold)
                {
                    // Killed in the fresh read with nothing to vouch for the kill (its test fails alone with no mutant
                    // active, or no test is named, or it timed out or under-ran): no evidence either way, so the cold
                    // full-suite run decides, as it does a warm-first survivor's. So does an unreached survivor whose
                    // point the fresh read didn't run either (#855).
                    status = MutantStatus.Pending;
                    TraceVerdict(status, unreachedFreshToCold ? "unreached-fresh-never" : "kill-recheck-control",
                        r.Passed, r.Failed);
                    DeferToCold(m, t.ElapsedMilliseconds,
                        ref unreachedFirstFresh ? ref UnreachedFirstFreshToCold
                            : ref unreachedFreshToCold ? ref UnreachedFreshNeverToCold
                            : ref firstTouchRead ? ref FirstTouchReadToCold
                                : ref unreachedRecheck ? ref UnreachedToCold : ref KillRechecksToCold,
                            coldVerdict: true);
                }
                else if (cleanReplayToCold)
                {
                    // A warm kill whose test failed again with no mutant active, that passed every covering test in a
                    // fresh worker: the whole suite decides whether the mutant's own build-up or a leftover failed it
                    // (#683). Recorded as a cold verdict, as a fresh read's unvouched kill is.
                    status = MutantStatus.Pending;
                    TraceVerdict(status, "clean-replay-cold", r.Passed, r.Failed);
                    CleanReplayCold.TryAdd(m.Id, 0);
                    DeferToCold(m, t.ElapsedMilliseconds, ref CleanReplaysToCold, coldVerdict: true);
                }
                else if (noTestAlone)
                {
                    status = MutantStatus.Pending;
                    ledger.Record(m.Id, status, t.ElapsedMilliseconds,
                        reason: $"{path}: no test of its own ran, beside other lanes and again alone, so it is unscored");
                    Interlocked.Increment(ref NoTestTwice);
                    TraceVerdict(status, "no-test-twice", r.Passed, r.Failed);
                }
                else if (r.UnderRan(tests.Length))
                {
                    // Still short after the definitive re-run: the covering tests never ran, so
                    // this is not a proven survivor. Score Killed — the conservative verdict this
                    // codebase gives every warm run it cannot trust (broken pipe, stuck host), and
                    // the same direction the cold path takes when a scoped run would exercise
                    // nothing ("run nothing -> exit 0 -> false Survived"). Never a clean survivor.
                    Interlocked.Increment(ref UnderRanKilled);
                    status = MutantStatus.Killed;
                    if (sweepKind == SweepKind.AloneRescore)
                    {
                        Interlocked.Increment(ref AloneUnderRan);
                    }

                    ledger.Record(m.Id, status, t.ElapsedMilliseconds, "covering tests under-ran",
                        reason: $"{path}: covering tests under-ran — {r.Ran} of {tests.Length} ran, twice");
                    TraceVerdict(status, "under-ran", r.Passed, r.Failed);
                }
                else if (sweepKind == SweepKind.Scoring && !confirmCold.Contains(m.Id) && (r.Cancelled || deadlineKill)
                    && BesideSpin(lane, t.Elapsed) is var spunHere
                    && AloneRescore.HoldsTimeout(r.Cancelled, requeuedOnce.ContainsKey(m.Id), LanesMax > 1, spunHere,
                        noTestStarted: worker.Prg && !worker.LastRunStarted))
                {
                    // A cooperative timeout beside other lanes on its second reading, a deadline guard's kill beside
                    // other lanes on its first, or either beside another lane's spin: a neighbour's mutant can do that
                    // (#854), so no verdict yet. Read again alone once the sweep is over.
                    status = MutantStatus.Pending;
                    var overrun = TimeoutOverrun(lastRunMs, tmo, expectedMs, OverstayOverrun());
                    var killed = new Verdict(MutantStatus.Killed, t.ElapsedMilliseconds,
                        r.Cancelled ? "cooperative timeout" : null, r.Cancelled ? null : r.KilledBy,
                        VerdictReason.Warm(path, r, tmo), r.Cancelled ? overrun : 0, DeadlineEnded: !r.Cancelled);
                    if (r.Cancelled)
                    {
                        // Counted at the top of the loop; the reading alone counts it again if it times out there.
                        Interlocked.Decrement(ref TimeoutKilled);
                    }
                    ledger.Record(m.Id, MutantStatus.Pending, t.ElapsedMilliseconds);
                    HeldForAlone[m.Id] = new HeldKill(m, envelope, NoTest: false, overrun, killed, Hard: false,
                        spunHere);
                    TraceVerdict(status, "held-for-alone", r.Passed, r.Failed);
                }
                else
                {
                    status = (r.Failed > 0 || r.Cancelled) ? MutantStatus.Killed : MutantStatus.Survived;
                    ledger.Record(m.Id, status, t.ElapsedMilliseconds, r.Cancelled ? "cooperative timeout" : null,
                        killedBy: r.Cancelled ? null : r.KilledBy, reason: VerdictReason.Warm(path, r, tmo),
                        deadlineEnded: status == MutantStatus.Killed && deadlineKill,
                        overrun: r.Cancelled ? TimeoutOverrun(lastRunMs, tmo, expectedMs, OverstayOverrun()) : 0);
                    TraceVerdict(status, r.Cancelled ? "coop-timeout" : "res", r.Passed, r.Failed,
                        requeued: mutantSpan is not null && r.Cancelled && !requeuedOnce.ContainsKey(m.Id));
                    // A shared-failure recheck runs lanes side by side too, so its snapshot kills go to the same recheck.
                    if (sweepKind is SweepKind.Scoring or SweepKind.SharedFailureRecheck && status == MutantStatus.Killed
                        && r.SnapshotFile is { } file)
                    {
                        SnapshotKills[m.Id] =
                            new SnapshotKill(m, r.KilledBy is { } uid ? [(uid, file)] : [], SuiteFinished: false);
                    }
                }
                if (!auditPass)
                {
                    ui.WarmFinished(lane, m, status, r.Cancelled && !killRecheckToCold, hardKill: false);
                }

                // Alone, the read confirmed the kill unless it survived or stayed unscored (#854).
                if (sweepKind == SweepKind.AloneRescore)
                {
                    ReadAlone(m, confirmed: status == MutantStatus.Killed);
                }

                if (ReferenceEquals(worker, sizedWorker))
                {
                    ObserveMutant();
                }

                var held = MeasureLane(worker, lane);

                // The drift watch (#297, retuned to a trend by #333). Budgets never move, so this
                // is what NOTICES: a worker whose reruns are quietly GROWING away from the
                // coverage pass's timings is retired before it starts squeezing the mutants
                // behind it — the failure that made Giraffe read 90.0% against an honest 67.5%
                // (#259). Growth, not height: a flat multiplier is contention, which belongs to
                // the machine and which recycling only makes worse (#320).
                var recycle = DriftVerdict.None;
                if (r.Cancelled)
                {
                    // Requeue-once, UNCONDITIONALLY (#320/#326). Split from recycle because the
                    // two treat different diseases: drift belongs to a WORKER and recycling
                    // cures it, while a contention squeeze — budgets sized on a quiet machine
                    // and spent on a busy one — belongs to the MACHINE, and recycling there
                    // spends more of the resource that is already short. Requeue is the only
                    // remedy that reaches contention we did not create (a shared CI runner),
                    // where no internal gate can help. Placement at the TAIL is the work: it
                    // moves the mutant past the window the squeeze occupied.
                    //
                    // ONCE, so a genuine hang costs one confirmation rerun and never a loop —
                    // it re-times-out wherever it lands next and keeps its Killed.
                    // Not a fresh read's timeout sent on to a cold run (#611): that run decides it, and a warm rerun
                    // as well would race it for the verdict. Nor one read alone (#858), with nothing to move past.
                    if (sweepKind != SweepKind.AloneRescore && !HeldForAlone.ContainsKey(m.Id)
                        && RunHistory.RequeuesTimeout(r.Cancelled, killRecheckToCold, requeuedOnce.ContainsKey(m.Id))
                        && requeuedOnce.TryAdd(m.Id, 0))
                    {
                        Interlocked.Increment(ref TimeoutRequeues);
                        // The requeue WITHDRAWS this mutant's timeout verdict, so the timeout it
                        // was counted for at the top of the loop goes with it — the rerun
                        // re-counts it if it times out again. Without this the summary's
                        // "(N by timeout)" double-counts every requeued hang, and on a squeeze it
                        // attributes a timeout to a mutant that ends up Survived. The UI tallies
                        // already unwind in WarmRequeued.
                        Interlocked.Decrement(ref TimeoutKilled);
                        // And the VERDICT goes with the counter. Withdrawing it from the counters
                        // alone would leave the ledger holding a Killed nobody stands behind: if
                        // the rerun never happens — Ctrl-C drains the queue, or a burst recycle
                        // below cannot spawn the replacement lane — the report would score that
                        // withdrawn reading rather than leaving the mutant unscored. Pending is
                        // the honest state, and it is outside the score's denominator. Recorded
                        // BEFORE the enqueue, so the only writer that can follow it is the rerun.
                        ledger.Record(m.Id, MutantStatus.Pending, t.ElapsedMilliseconds);
                        if (!auditPass)
                        {
                            ui.WarmRequeued(lane, m);
                            if (Interlocked.Exchange(ref requeueWarned, 1) == 0)
                            {
                                ui.Note(
                                    $"  ! lane {lane}: mutant #{m.Id} timed out and is re-scored once later in the sweep — a budget spent under contention looks exactly like a hang, and only the second reading tells them apart. No budget was moved.");
                            }
                        }

                        queue.Enqueue(m);
                    }

                    // The burst rule keeps RECYCLE and nothing else. Consecutive timeouts on
                    // distinct mutants with nothing completing between are the worker's problem,
                    // not theirs — the drift signature in the regime where the budget ceiling
                    // sits too close to healthy cost for a completed run to reveal it first.
                    if (drift.CoopTimeout(m.Id))
                    {
                        recycle = DriftVerdict.TimeoutBurst;
                        Interlocked.Increment(ref BurstRecycles);
                    }
                }
                else if (r.UnderRan(tests.Length) || IsGuardKill(r))
                {
                    // A guard kill ran until the watchdog fired its deadline, so its elapsed is the
                    // watchdog's, not the worker's pace: ~1 s against a prediction of a few ms. Read
                    // as a rerun, a few in one window recycled healthy workers (Kevlar: 15 -> 29
                    // drift recycles a run once the await guard made ~140 hangs guard kills, E544).
                    drift.CompletedUnmeasurable();
                }
                else if (drift.Completed(lastRunMs,
                    budget.TryPredictedMs(ranUids, out var predicted) ? predicted : null))
                {
                    recycle = DriftVerdict.SustainedDrift;
                    Interlocked.Increment(ref DriftRecycles);
                }

                // A lane holding more than its share of the memory (#609) is replaced between mutants, as a drifting
                // one is: Fluid's ForLoopUsageTests loads every template it compiles into the default context, and
                // one lane kept them until it held 10 GB of a 14 GB cap, where a cold run beside it would not fit.
                var overMemory = recycle == DriftVerdict.None && poisonedBy is null && LaneCeilingBytes > 0
                    && held > LaneCeilingBytes;
                if (overMemory)
                {
                    Interlocked.Increment(ref MemoryRecycles);
                    if (!auditPass && Interlocked.Exchange(ref memoryRecycleWarned, 1) == 0)
                    {
                        ui.Note($"  ! lane {lane}: worker recycled — it held {MemoryPlan.Gb(held!.Value)} after its last "
                            + $"mutant, over a lane's share of the memory ({MemoryPlan.Gb(LaneCeilingBytes)}). "
                            + "Between mutants, so scored verdicts stand.");
                    }
                }

                // A voided first-touch read's worker ran the file's tests with the mutant active, tests that fail in that
                // order with none: it goes before the next mutant finds what they left.
                if (recycle != DriftVerdict.None || poisonedBy is not null || overMemory || fileReadVoided)
                {
                    // Loud on first fire only — one line per run, not per recycle. The trust
                    // note and the counters carry the totals.
                    if (recycle != DriftVerdict.None && !auditPass && Interlocked.Exchange(ref recycleWarned, 1) == 0)
                    {
                        ui.Note(recycle == DriftVerdict.SustainedDrift
                            ? $"  ! lane {lane}: worker recycled — its reruns had drifted, getting steadily slower against what the coverage pass predicted. No budget was stretched; scored verdicts stand."
                            : $"  ! lane {lane}: worker recycled — {DriftDetector.BurstK} consecutive mutants timed out in it, which is the worker's problem and not theirs. Each is re-scored once, outside that process.");
                    }

                    var why = recycle switch
                    {
                        DriftVerdict.SustainedDrift => "recycle-drift",
                        DriftVerdict.TimeoutBurst => "recycle-burst",
                        _ when overMemory => "recycle-memory",
                        _ when poisonedBy is null && fileReadVoided => "first-touch-read-voided",
                        _ => "clean-replay-poisoned",
                    };
                    worker = await SwapWorkerAsync(worker, why, gap, lane, midMutant: false,
                        ownFolder: poisonedBy is { } vetting && !replayable.ContainsKey(vetting));
                    if (worker is null)
                    {
                        return;
                    }

                    drift = new DriftDetector();
                    if (poisonedBy is { } vet && !replayable.ContainsKey(vet))
                    {
                        // The replacement worker has run nothing yet: the test's two runs there say whether its replay
                        // can speak for a worker at all. Then it goes too, passed or not: those runs built whatever the
                        // test caches with no mutant active, and the next mutant must find nothing built, or a mutant
                        // seen only while a cache is built (as this one was) would pass.
                        var ok = await ReplaysCleanTwiceAsync(worker, vet, mutantSpan);
                        if (ok is false && replayable.TryAdd(vet, false))
                        {
                            Interlocked.Increment(ref CleanReplayUnreplayable);
                        }
                        else if (ok is true)
                        {
                            replayable.TryAdd(vet, true);
                        }

                        worker = await SwapWorkerAsync(worker, "clean-replay-vet", gap, lane, midMutant: false);
                        if (worker is null)
                        {
                            return;
                        }
                    }
                }
            }
            // On abort the worker may already be gone (shared SIGINT) — a broken pipe on the
            // polite goodbye must not fault the sweep.
            try
            {
                await worker.ByeAsync();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                worker.Kill("bye-failed");
            }
        }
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
        /// <summary>Every mutant this phase ran, by id: a cold run decides its verdict (#567).</summary>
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
        // Kevlar's 76 probes inside its warm phase, few enough to add no more than a lane or so of CPU each.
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
                // Last run's killer (#501), or a likely one (the cold probe), alone in a fresh process: a kill there is
                // observed like any other, and costs a test or a few where the run below costs the suite. Anything else
                // falls through to that run. A fresh worker runs one test at a time, as a lane does, so it waits for a
                // probe slot and not for the admission below, which prices every process as a whole-suite run: behind
                // that, Kevlar's probes ran one at a time at 24 lanes and outlasted the warm phase by 58 s. Only where
                // the lanes don't fit at their expected size does it also wait for memory, as one more lane (#626). A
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
                // The limit that ended the last attempt, for a hang (#612): the stall window, the deadline or the hard
                // kill. 0 when none did.
                var hangLimitMs = 0;
                // One cold attempt. Factored out because an apparent SURVIVOR from a bailing run
                // cannot be believed until its count or a plain re-run says so — see the confirmation below.
                async Task<(MutantStatus Status, string? Inferred, string? KilledBy, string? Evidence, SnapshotKill? Snapshot)> RunOneAsync(
                    bool withBail)
                {
                    hangLimitMs = 0;
                    // A copy of the tests' folder no other process has run in (#880), removed once the attempt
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
                        // spent to learn nothing. On a suite whose cold mutants mostly die (Kevlar: ~130
                        // of 165) this is the difference between a full suite each and a couple of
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
                    // Stderr is read line by line so our cold worker's killed-by line (#467) is caught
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
                        // is exactly the opacity that made the Polly tail unreadable.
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
                    // pipe open — e.g. an ASP.NET in-memory host a mutant kept from disposing (alba) —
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
                    // Our own cold workers name the test that failed (#467); a bare exec cannot, and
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
                    // ... and the test it failed on, which names the kill when it resolves to one of this run's tests
                    // (#501). Read apart from lastOutput, which is only ever a green run's.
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
                            // Unreadable output names nobody; the kill stands on the exit code as it always has.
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
                // re-run. Over 267 Kevlar re-runs of a full count the re-run never found a real kill,
                // and 6 of its 7 kills were unrelated flakes and hangs (#494).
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

                // A hang's limit against what a clean cold run is expected to take (#612).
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

    /// <summary>The warm sweep's mechanics counters, frozen once the sweep completes — the report
    /// reads this record, never the live scheduler.</summary>
    private sealed record SweepStats(
        long WarmMs, int TimeoutKilled, int CrashKilled, int Respawns, int Requeued, int UnderRanKilled,
        IReadOnlyList<(Mutant M, int Ceiling)> HardKills, IReadOnlyDictionary<int, int> BudgetOf,
        WarmRecycles Recycles, int ColdConfirmations, int WarmFirstRechecks, int OffFlowRechecks, int LanesMax,
        int RunsAnswered, int SetupHardKills, int TestHardKills, AloneRescoreTally Alone = default)
    {
        /// <summary>Every warm run of the sweep was hard-killed with no test running (#820): stuck in the suite's
        /// set-up, not on a mutant, so its kills score nothing. The number of those runs, or 0.</summary>
        public int SystemicHardKills => RunsAnswered == 0 && TestHardKills == 0 ? SetupHardKills : 0;

        /// <summary>Two suites' sweeps as the run's (ADR 0002): counts add, the widest sweep's lanes stand.</summary>
        public static SweepStats Plus(SweepStats a, SweepStats b) => new(
            a.WarmMs + b.WarmMs, a.TimeoutKilled + b.TimeoutKilled, a.CrashKilled + b.CrashKilled,
            a.Respawns + b.Respawns, a.Requeued + b.Requeued, a.UnderRanKilled + b.UnderRanKilled,
            [.. a.HardKills, .. b.HardKills],
            a.BudgetOf.Concat(b.BudgetOf.Where(kv => !a.BudgetOf.ContainsKey(kv.Key)))
                .ToDictionary(kv => kv.Key, kv => kv.Value),
            a.Recycles.Plus(b.Recycles), a.ColdConfirmations + b.ColdConfirmations,
            a.WarmFirstRechecks + b.WarmFirstRechecks, a.OffFlowRechecks + b.OffFlowRechecks,
            Math.Max(a.LanesMax, b.LanesMax), a.RunsAnswered + b.RunsAnswered, a.SetupHardKills + b.SetupHardKills,
            a.TestHardKills + b.TestHardKills, a.Alone.Plus(b.Alone));
    }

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
        // Mutants also hit outside any test, tried warm on their named tests first (#387).
        IReadOnlyList<Mutant>? WarmFirst = null,
        // How many of WarmFirst are there for a hit under a type initializer (#825), not one outside any test.
        int TypeInitFirst = 0,
        // Mutants hit off their test's flow and attributed to the running test, decided warm.
        IReadOnlyList<Mutant>? OffFlow = null,
        // Verdicts taken from the run history without re-running them (#502).
        ReuseSummary? Reuse = null,
        // The target files the tests compile their own copy of, as one sentence (#572).
        string? Linked = null,
        // The coverage pass's seconds when the default recheck skipped itself for them, else 0 (#614).
        double RecheckSkippedS = 0,
        // Which target a mutant belongs to, in a run with several (ADR 0002); null for a run's only target.
        Func<Mutant, string>? TargetOf = null,
        // Every suite's first-touch scan, in a run with several (ADR 0002); null for a run's only suite, whose scan is
        // FirstTouch.
        IReadOnlyList<FirstTouchScan>? FirstTouches = null,
        // Each suite's warm sweep for the MUTATE_TIMING dump, in a run with several; null for a run's only suite.
        IReadOnlyList<SuiteTiming>? Timings = null,
        // Every mutant the build made, in scope or not: a detached run's mutant handles are keyed over it (#641).
        IReadOnlyList<Mutant>? KeyCatalog = null,
        // Each test's unmutated duration, from every suite's coverage pass (the first suite's, for a uid two share).
        IReadOnlyDictionary<string, double>? Baselines = null,
        // The tests the reports name (#646), by suite.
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
        // A leak that spreads speaks over one confined to a class or two (#685).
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
            // #110 / G-100: would-be survivors whose covering tests under-ran the coverage set
            // (test-id drift). Each was re-checked once; those still short were scored Killed,
            // not Survived. Surfaced so a systematic drift is visible, not a silent score shift.
            ui.Report(
                $"  note      : {sweep.Requeued} would-be survivor(s) re-checked (covering tests under-ran); {sweep.UnderRanKilled} still short → scored Killed, not Survived (possible test-id drift)");
        }
        // #297/#320: the drift watch fired. Said out loud because a silently-absorbed slowdown is
        // exactly what let #259 inflate Giraffe's score for months — and because these counters
        // are the surface the CI guard asserts stay at zero. Two lines, not one, because the two
        // halves now fire independently: requeue-once is unconditional on a coop-timeout, so a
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
        // #334: the totals behind the one live note above. The band this covers is the QUIET one —
        // a run can pile up ten thousand failed binds without the drift watch's 500 ms tolerance
        // ever clearing, which is precisely the case CI has a guard for and a user's run did not.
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
                // #825's are there for a type initializer: a warm kill stands, and only the cold run runs every test that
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
        // A detached run (#641) also keeps every mutant in a form its queries read: handle, change, verdict, tests.
        if (RunReporter.Current is { } reporter)
        {
            reporter.WriteResults(RunResults.From(outcome, ctx.KeyCatalog ?? outcome.Catalog,
                Directory.GetCurrentDirectory(), reportedCoverage ??= ctx.ReportedCoverage(),
                ctx.Baselines ?? new Dictionary<string, double>(), ctx.Tests ?? ReportTests.None,
                TrustNotesOf(), ctx.TargetOf, ctx.TargetFileName, sweep.TimeoutKilled + sweep.CrashKilled,
                ctx.Aborted, divergent: ctx.Audit?.Divergences.Select(d => d.Mutant.Id).ToList()));
        }
        // #820: every warm run stuck with no test running, so nothing here is a result: 1, as an empty baseline exits.
        return sweep.SystemicHardKills > 0 && !ctx.Aborted
            ? ExitCodes.NoResult
            : ExitCodes.ForReport(outcome, ctx.Aborted, plan.ThresholdBreak);

        IReadOnlyList<string> TrustNotesOf() => TrustNotes.For(ctx.Audit, trustScan, ctx.Recovery,
            ctx.Sweep.Recycles.Plus(ctx.AuditRecycles), ctx.Binds, ctx.Reuse, outcome.FirstTouchLeftWarm, ctx.Linked,
            // Contained only when one suite failed its second pass, as the summary row says (#685).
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

        /// <summary>The baseline ran zero tests (#362). The question is whether ANY runner can see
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
        // Changed files skipped as generated are the one cause a flag undoes (#822).
        var hint = generated > 0
            ? $"; {generated} changed file(s) were skipped as generated: pass --include-generated to mutate them"
            : "";
        Console.WriteLine($"  --since {plan.Since}: {why} since merge-base {mergeBase} — nothing to mutate{hint}.");
        // A detached run's status says so too, or `status` reads a bare "completed" (#685).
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

    /// <summary>How many of the skipped generated files the run's scope would otherwise have mutated (#822): those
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

    /// <summary>Why a build left no mutants (#822): the generated files in scope it skipped, when there are any, since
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
