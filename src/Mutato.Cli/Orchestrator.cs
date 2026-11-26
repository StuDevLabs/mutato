using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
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
public static class Orchestrator
{
    public static async Task<int> RunAsync(MutateOptions opts)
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
            var exitCode = await RunPlanAsync(plan, run);
            run?.SetTag("exit_code", exitCode);
            return exitCode;
        }
        finally
        {
            SetupLog.FlushUnclaimed();
        }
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

    private static async Task<int> RunPlanAsync(RunPlan plan, Activity? run)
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

        if (BuildAndInstrument(plan) is not { } build)
        {
            buildPhase?.Stop();
            return 1;
        }

        buildPhase?.SetTag("mutants", build.Catalog.Count);
        buildPhase?.SetTag("reused", RunTrace.Build is { AnyInstrumented: false });
        buildPhase?.Stop();
        if (abort.Aborted)
        {
            Console.Error.WriteLine("aborted (Ctrl-C) — nothing was mutated or scored.");
            return 130;
        }
        var (catalog, tests, targetFileName, recovery, idBases, builtTargets) = build;
        // The run's targets in its order, each with its id base (ADR 0002); a run's only target owns every id.
        IReadOnlyList<BuiltTarget> targets = builtTargets ?? [
            new BuiltTarget(plan.Project, targetFileName, 0, catalog.Count)
        ];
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
                return SinceNothingToMutate(plan, "no mutants in the changed lines");
            }
        }

        var testDir = Path.GetDirectoryName(tests)!;
        var tBuild = sw.Elapsed;

        // A target file the test project compiles into itself (#572): a survivor there may be tested after all, and only the
        // run can say why. Said now, beside the build, and again in the report's trust banner.
        var linked = LinkedSources.Find(catalog, LinkedSources.DocumentsOf(tests)) is { Count: > 0 } shared
            ? LinkedSources.Describe(shared, Path.GetFileName(tests), Directory.GetCurrentDirectory())
            : null;
        if (linked is not null)
        {
            SetupLog.Line($"  ! {linked}");
        }

        var hostDecision = HostGate.EvaluateDetailed(testDir, plan.Host);
        if (hostDecision.Host is { } settled)
        {
            SetupLog.Default(SetupFact.Host, RunCards.Esc(settled));
        }
        if (hostDecision.Host is not { } effHost)
        {
            if (hostDecision.ServerProbeWorthwhile)
            {
                await ReportServerModeProbeAsync(tests, testDir, Refusal.UnbindableHost, abort.Token);
            }
            return 1;
        }

        // No runtime to deploy, and no copy-count to police: the runtime (MutantContext) is
        // injected into the instrumented target, and every OTHER copy of it — the hooks'
        // Mutato.Runtime.dll beside the tests, the host's own — aliases the same corlib state
        // cells (see MutantContext's class doc). Nothing needs copying, patching, deleting, or
        // redirecting. The cold .cctor subprocess unifies through the same cells, seeded from
        // the MUTANT_ACTIVE_ID env var by whichever copy loads first.

        // Type-initialization code: .cctor bodies and initializers by name, plus the helpers only
        // they reach (StaticInitReach in csc-mutato). Each runs once per process, before any warm
        // mutant is active, so a warm lane would report it Survived without ever running it.
        // A lazy static initialization (LazyStaticInit, #569) runs its check on every call, but only
        // the first decides anything, and a warm lane has made that one before the mutant is active.
        var cold = catalog.Where(m => m.RunsOncePerProcess).ToList();
        var warm = catalog.Where(m => !m.RunsOncePerProcess).ToList();
        // Presentation boundary (E31): plain lines when piped/--plain, an inline live
        // dashboard on an interactive terminal. Build/instrument output above stayed
        // plain on purpose — it scrolls; the live region spans baseline → sweep.
        await using var ui = RunUi.Create(plan.Plain);
        ui.AbortRequested = abort.RequestAbort;
        abort.Token.Register(() => ui.Note("  aborting (Ctrl-C) — finishing in-flight mutants; press again to kill"));
        var scopeLabel = ScopeLabel(plan);
        ui.CatalogReady(displayName, catalog.Count, catalog.Count(m => m.Source is not null),
            scopeLabel, warm.Count, cold.Count, plan.Workers);

        // Before anything runs, so a run's leftovers can be told from files the user already had.
        var snapshotRoot = Path.GetDirectoryName(plan.TestsProject);
        var snapshotsBefore = SnapshotFiles.Present(snapshotRoot);

        // Warm/coverage workers run out-of-process (`dotnet exec Mutato.Cli.dll --worker`);
        // WorkerPool owns the spawn recipe (incl. the synthesized shared-framework
        // runtimeconfig) and hands back a Worker to talk to each one over stdio.
        // A selection the bare cold exec can't spell would let the tests it leaves out decide cold verdicts: refuse it
        // now, before the baseline spends anything.
        if (ColdSelectionProblem(plan.Selection, effHost, tests, testDir) is { } coldProblem)
        {
            Console.Error.WriteLine(coldProblem);
            return 1;
        }

        using var pool = new WorkerPool(
            tests,
            Assembly.GetEntryAssembly()!.Location,
            plan.Host,
            plan.Selection,
            effHost,
            idBases);
        pool.TraceRun = run;
        // #334: a worker that keeps failing to bind one assembly name says so, unprompted, and the
        // run says it once. Loud on FIRST fire only — the same rule the recycle warning follows
        // below; the summary note and the trust banner carry the totals. Report only: this never
        // recycles anything and never moves a budget.
        pool.OnFirstRecurringBind = b => ui.Note(
            $"  ! a warm worker has asked for {b.Assembly} at least {b.Count:N0} times and never got it. Nothing caches a "
            + "failed bind, so every reflection touch re-fails and the runtime pins an exception per attempt — "
            + "the shape behind #298's rerun slowdown. Usually a version skew; the version above is the one asked for.");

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
        // Each target's setup names the framework its own assembly was built for, as a run of it alone does; the suite,
        // the configuration and the selection are the run's.
        var suiteId = plan.TestsProject is { } setupProject
            ? HistoryStore.SuiteId(setupProject)
            : Path.GetFileName(tests);
        var setups = targets.Select(t => RunHistory.SetupOf(
            suiteId,
            RunHistory.TargetFrameworkOf(Path.Combine(Path.GetDirectoryName(tests)!, t.TargetFileName)),
            plan.Bt.Configuration,
            plan.Selection)).ToArray();
        // The suite-wide records (the second unmutated pass, the memory measured) go by the first target's.
        var historySetup = setups[0];

        string SetupOf(Mutant m) => setups[TargetIndexOf(targets, m.Id)];
        // Before any worker starts, so nothing this run writes beside the tests is in it.
        var testBuild = historyFile is not null && plan.Recheck != RecheckMode.Off
            ? RecheckMemory.BuildFingerprint(testDir)
            : null;
        // Only the default recheck takes the history's answer: --recheck asks for the pass itself. The files are read
        // again when the answer would be taken, every target's as at the start, so a failed pass another run saved since
        // the start still counts.
        Func<string?, RecheckRecord?>? rememberedRecheck = testBuild is { } builtTests && plan.Reuse
            && plan.Recheck == RecheckMode.Auto && plan.HistoryPaths is { } recheckPaths
            ? host =>
            {
                RecheckRecord? Taken(RunHistory h) => RecheckMemory.Skippable(h, builtTests, RunHistory.EngineVersion,
                    host ?? effHost, historySetup, RunHistory.Today);

                return Taken(historyFile!) is null
                    ? null
                    : Taken(RunHistory.Union(recheckPaths.Select(p => RunHistory.Load(p, TextWriter.Null)).ToList()));
            }
        : null;

        // 2. Coverage pass (one worker): baseline + which tests cover each mutant.
        // A red baseline stays red on every host. Retrying it on another host would only hide a test
        // that is flaky or depends on parallel timing, and the mutant runs would meet that test again.
        if (await RunBaselineAsync(pool, ui, testDir, plan.Recheck, run, attempt: 1, rememberedRecheck,
                (plan.TestsProject, plan.Selection)) is not { } baseline)
        {
            return abort.Aborted ? 130 : 1;
        }
        if (abort.Aborted)
        {
            await ui.StopAsync();
            Console.Error.WriteLine("aborted (Ctrl-C) after the baseline — no mutants were scored.");
            return 130;
        }
        // "Green" means the suite ran and nothing failed — a baseline that ran NO tests is not
        // green, it is unmeasured (#362), and the gate below refuses it before it can score.
        ui.BaselineResult(baseline.Failed == 0 && baseline.Passed > 0, baseline.Passed, baseline.Failed,
            baseline.Cases);
        // Said once, plainly: mutato changed how a test library behaves inside its own hosts.
        foreach (var q in baseline.Quirks.Where(q => q.Outcome == SuiteQuirks.Outcome.Applied))
        {
            ui.Note($"  quirks    : {q.Detail} — snapshot-name uniqueness check relaxed so warm lanes can rerun tests");
        }
        // Before anything is scheduled, and before --baseline-only returns: a suite that cannot be
        // run twice in one process makes every warm verdict suspect, which is worth knowing whether
        // or not this run goes on to mutate anything.
        var recheckView = new BaselineOutcomeView(baseline.Passed, baseline.Recheck, baseline.RecheckFile,
            baseline.RememberedRecheck);
        FirstTouchScan.ReportIdempotence(ui, recheckView);

        // A baseline that ran NO tests must not green anything (#362). The red gate below only
        // tests for failures, and 0 passed / 0 failed is not red — so a host that mis-parses its
        // arguments, a filter that matches nothing, or an adapter that fails discovery quietly
        // would all sail through to a published score (FusionCache on xunit.v3 4.x: "baseline
        // green (0 tests)", 51 cold mutants Killed off the host rejecting its own argv, 100%).
        // The engine refuses to say rather than fabricate: abort, naming the host and the
        // filter so the cause is visible. --baseline-only reports it as a failure too — its
        // whole job is "would a real run be trustworthy?", and the answer here is no.
        if (baseline.Passed == 0 && baseline.Failed == 0)
        {
            await ui.StopAsync();
            Console.Error.WriteLine(
                $"baseline ran NO tests (host: {effHost}, test selection: {plan.Selection?.Describe() ?? "<none>"}) — aborting; "
                + "a suite that did not run cannot green a baseline.");
            Console.Error.WriteLine(
                "check that the host can discover this suite (try --host mtp, or --host vstest) and that any --test-class "
                + "and --exclude-test-class leave a class with tests; --baseline-only re-checks without mutating.");
            // Turn that "check…" into an answer: ask the suite's own runner, over server mode,
            // whether IT can see any tests. Discovery only, and it binds no platform type, so it
            // separates "mutato's host did not bind this suite" from "this suite has no tests" —
            // the one distinction the empty baseline cannot make on its own.
            await ReportServerModeProbeAsync(tests, testDir, Refusal.EmptyBaseline, abort.Token, plan.Selection);
            return 1;
        }

        // A red baseline poisons every verdict downstream (a mutant "killed" by a test that
        // fails anyway proves nothing) — stop here instead of reporting unreliable numbers.
        if (baseline.Failed != 0 && !plan.BaselineOnly)
        {
            await ui.StopAsync();
            Console.Error.WriteLine(
                $"baseline NOT green: {baseline.Passed} passed, {baseline.Failed} failed — aborting, mutation verdicts against a failing suite are meaningless.");
            if (File.Exists(baseline.CovFile + ".fail"))
            {
                Console.Error.WriteLine("first failures:");
                foreach (var l in File.ReadLines(baseline.CovFile + ".fail").Take(10))
                {
                    Console.Error.WriteLine("  " + l);
                }
            }
            Console.Error.WriteLine(
                "fix or exclude the failing tests (--exclude-test-class <class>), then rerun; --baseline-only re-checks without mutating.");
            if (ConfigurationHint(plan.Bt.Configuration) is { } hint)
            {
                Console.Error.WriteLine(hint);
            }
            return 1;
        }

        if (plan.BaselineOnly)
        {
            await ui.StopAsync();
            if (File.Exists(baseline.CovFile + ".fail"))
            {
                Console.WriteLine("  first baseline failures (instrumentation is not behaviour-preserving here):");
                foreach (var l in File.ReadLines(baseline.CovFile + ".fail").Take(15))
                {
                    Console.WriteLine("    " + l);
                }
            }
            if (baseline.Failed != 0 && ConfigurationHint(plan.Bt.Configuration) is { } hint)
            {
                Console.WriteLine("  " + hint);
            }
            // 1, not 2: a red baseline is "no trustworthy result", and 2 means only "below break".
            return baseline.Failed == 0 ? ExitCodes.Completed : ExitCodes.NoResult;
        }

        var coverage = CoverageMap.Load(baseline.CovFile);
        // The lanes and cold runs memory has room for (#609): fewer lanes where a test process grows too far for the
        // run's own concurrency to fit. Sized here, before anything reads the lane count; said with the slow-test note,
        // last before the sweep.
        var memoryRemembered = historyFile?.Memory.FirstOrDefault(r => r.Setup == historySetup);
        var memory = MemoryPlan.Size(plan.Workers, plan.WorkersSet, MemoryLimit.Bytes, Environment.WorkingSet,
            baseline.FirstPassPeakBytes, memoryRemembered);
        if (memory.Capped)
        {
            plan = plan with { Workers = memory.Lanes };
        }
        // Left to the default, the warm sweep may grow past physical cores when the suite mostly waits
        // (LaneSizing). Cold runs keep the count they had: the ones held only to the memory limit follow
        // physical cores, so more lanes can't take them past the memory the run has. Not where memory already holds
        // the lanes below that count.
        LaneGrowth? growth = null;
        if (!plan.WorkersSet && !memory.Heavy && LaneSizing.CpuTarget(plan.Workers, CpuTopology.PhysicalCores(), Environment.ProcessorCount,
                baseline.SuiteCpu, TimeSpan.FromMilliseconds(baseline.SuiteWallMs)) is var target && target > plan.Workers)
        {
            growth = new LaneGrowth(target, plan.Workers, memory.BudgetBytes);
            ui.Note($"  lanes     : up to {target} warm lanes, from {plan.Workers}, as memory allows: the coverage pass kept "
                + $"{baseline.SuiteCpu / TimeSpan.FromMilliseconds(baseline.SuiteWallMs):F2} core(s) busy, so its tests mostly wait · -w sets a count");
        }
        if (coverage.CaseEnvelope.Count > 0)
        {
            ui.Note($"  envelope guard armed: {coverage.CaseEnvelope.Count} tests declared a baseline operation size (max {coverage.CaseEnvelope.Values.Max():F0})"
                + (coverage.CaseEnvelope.Count <= 3
                    ? $" [{string.Join(" | ", coverage.CaseEnvelope.Keys.Select(k => k.Length > 60 ? k[..60] : k))}]"
                    : ""));
        }

        // A static-init-only helper is routed cold by inference, unlike a .cctor body, so it only
        // needs the cold run if the coverage pass saw it execute. One it never saw (a branch
        // initialization never takes, a type no test touches) stays warm, where it is scored
        // NoCoverage: a green cold run would call it a survivor though the site never ran.
        // Initialization during discovery still counts: coverage records it under "*".
        // A lazy static initialization (#569) is routed the same way, by syntax, and owes the same coverage.
        var unrunHelpers = cold.Where(
            m => (m.IsStaticInit || m.IsLazyInit) && !coverage.Map.ContainsKey(m.Id)).ToList();
        if (unrunHelpers.Count > 0)
        {
            var back = unrunHelpers.ToHashSet();
            cold.RemoveAll(back.Contains);
            warm.AddRange(unrunHelpers);
        }

        // "*" is the runtime's process sentinel: the mutant executed where no test was
        // attributable — fixture construction, ASP.NET host startup, TestServer request
        // threads (the ambient test context doesn't flow there). No uid list can re-run
        // that context: a warm host matches nothing on "*", runs zero tests, and the
        // passed-count gate can only guess (Swashbuckle: 21/30 mutants scored Killed on
        // no evidence). Like .cctor mutants these are not warm-schedulable — replay each
        // against the FULL suite in a fresh process (the cold phase), where startup
        // re-executes and the verdict is observed, not inferred.
        //
        // That reasoning needs the mutant to have ONLY "*". One that also has named covering tests
        // can be run warm against those first (#387): a test failing there is an observed kill, so
        // only a mutant that gets through them still owes the cold run that replays "*".
        var starCovered = warm.Where(
            m => coverage.Map.TryGetValue(m.Id, out var u) && u.Contains(CoverageMap.Sentinel)).ToList();
        if (starCovered.Count > 0)
        {
            var starOnly = starCovered.Where(m => coverage.Map[m.Id].Length == 1).ToList();
            var reroute = starOnly.ToHashSet();
            warm.RemoveAll(reroute.Contains);
            cold.AddRange(starOnly);
            ui.Note(
                $"  {starCovered.Count} mutant(s) covered outside any test context (fixture/app-startup) → {starOnly.Count} cold full-suite runs, "
                + $"{starCovered.Count - starOnly.Count} warm first on their named tests, cold only if they survive");
        }

        // The run history: what earlier runs learned about each mutant (#501, #502). Read before the first-touch scan,
        // which takes the marks earlier runs left (#611).
        var history = plan.HistoryPath is { } historyPath && historyFile is not null && historyKeys is not null
            ? LoadHistory(historyPath, historyFile, historyKeys, plan, catalog, coverage, ui)
            : null;
        var knownKillers = history?.KnownKillers ?? new Dictionary<int, string[]>();

        // What decides each covered mutant, for the history to record and for reuse to compare: its route, and its
        // covering tests by name and by their code.
        var historyHost = baseline.WorkerHost ?? effHost;
        // One per target: a target's own code is left out of what its tests reach, since its mutants are keyed by their
        // own member, but every other target's is in, so an edit to one target re-runs the reused verdicts of another
        // whose tests reach it, as a run of that other target alone would.
        var testCodes = history is not null
            ? targets.Select((t, k) => FingerprintTestCode(tests, [t.TargetFileName], coverage, k == 0 ? ui : null,
                plan.TestsProject is { } testsProject ? Path.GetDirectoryName(Path.GetFullPath(testsProject)) : null))
                .ToArray()
            : null;
        // Test code that can't be read matches nothing, so nothing is reused.
        var unreadable = Guid.NewGuid().ToString("N");

        string AllCodeOf(int k) => testCodes?[k]?.All ?? unreadable;

        string CodeOf(int k, string name) => testCodes?[k]?.Of(name) ?? unreadable;

        var suiteNamesOf = targets.Select((_, k) => RunHistory.Fingerprint(coverage.CaseMs.Keys
            .Concat(coverage.Names.Uids).Distinct()
            .Select(coverage.Names.NameOf).Append(CoverageMap.Sentinel + "\0" + AllCodeOf(k)))).ToArray();
        var suiteNames = suiteNamesOf[0];

        uint SuiteOf(Mutant m) => suiteNamesOf[TargetIndexOf(targets, m.Id)];

        // 2b. First-touch-only reroute (#170). Diff the two unmutated coverage passes: a mutant
        // covered in pass 1 and absent in pass 2 lives in code that executes ONCE per process —
        // behind a static memo, a Lazy<T>, one-time registration. A warm lane can never evaluate it
        // honestly, because by the time the lane reaches it some earlier mutant has already filled
        // the cache: the mutation goes inert (a false Survivor), and the leftovers it froze go on to
        // falsely kill the equivalent mutants that share the lane. This generalises the .cctor
        // reroute above from a NAME CHECK to a MEASUREMENT, so it also catches the cases a name
        // cannot see. The fix is the same: evaluate them in a fresh process, where they are the
        // first toucher and the verdict is observed rather than inferred.
        var coldBudget = ColdBudget.For(baseline.SuiteWallMs);
        // The history's answer names mutants by key; this run's ids for them.
        IReadOnlySet<int>? rememberedFirstTouch = null;
        if (baseline.RememberedRecheck is { } remembered && historyKeys is not null)
        {
            var keyed = remembered.FirstTouch.ToHashSet();
            rememberedFirstTouch = historyKeys.Where(kv => keyed.Contains(kv.Value)).Select(kv => kv.Key).ToHashSet();
        }
        // The mutants an earlier run's pass found first-touch only, under the same member and suite (#611).
        uint FirstTouchKeyOf(Mutant m) => RunHistory.FirstTouchKey(SuiteOf(m), m.MemberHash);

        var markedFirstTouch = history is null
            ? new HashSet<int>()
            : catalog.Where(m => history.Keys.TryGetValue(m.Id, out var key)
                    && history.File.Entries.TryGetValue(key, out var e)
                    && RunHistory.MarkedFirstTouch(e, FirstTouchKeyOf(m), historyHost, SetupOf(m)))
                .Select(m => m.Id).ToHashSet();
        var firstTouch = new FirstTouchScan(
            recheckView,
            coverage.Map,
            warm,
            cold,
            plan.Workers,
            coldBudget.EstimatedRunMs,
            rememberedFirstTouch,
            markedFirstTouch);
        firstTouch.Apply(ui);

        // The first-touch mark this run gives a mutant: its pass, or an earlier run's mark that still holds, found it.
        uint? FirstTouchMarkOf(Mutant m) => firstTouch.AllFirstTouch.Contains(m.Id) || markedFirstTouch.Contains(m.Id)
            ? FirstTouchKeyOf(m)
            : null;
        // After the scan: one it just moved cold is decided there and has nothing to confirm.
        // Off-flow kills still repeat in a fresh worker, as warm-first ones do: this is pooled-context
        // code, where a lane's leftovers are likeliest to show (#387).
        var (warmFirst, offFlow) = CoverageMap.RouteByAttribution(warm, coverage);
        if (offFlow.Count > 0)
        {
            ui.Note(
                $"  {offFlow.Count} mutant(s) hit off their test's async flow, attributed to the test running then → warm, no cold run");
        }
        var recheckUnanswered = ((plan.Recheck != RecheckMode.Off && !baseline.RecheckSkipped) || baseline.Quirks.Any(
                q => q.Outcome != SuiteQuirks.Outcome.Applied))
            && !firstTouch.Ran;
        if (recheckUnanswered)
        {
            // Requested but no reply: the worker died or hung on the second pass.
            // Silence here would read as "checked, all fine" — the one thing it must not.
            ui.Note(
                "  ! --recheck: the second unmutated pass did not complete — no idempotence check, no first-touch scan");
        }

        // The run's verdict state, owned in one place: phases record into the ledger, the report
        // snapshots it. The catalog itself stays immutable data.
        var ledger = new VerdictLedger();
        var warmCovered = CoverageMap.MarkCoverage(warm, coverage.Map, ledger);
        var tCoverage = sw.Elapsed;
        var noCoverage = warm.Count - warmCovered.Count;

        var routeOf = new Dictionary<int, HistoryRoute>();
        var warmFirstRouted = warmFirst.Select(m => m.Id).ToHashSet();
        foreach (var m in warmCovered)
        {
            routeOf[m.Id] = warmFirstRouted.Contains(m.Id) ? HistoryRoute.WarmFirst : HistoryRoute.Warm;
        }
        foreach (var m in cold)
        {
            routeOf[m.Id] = HistoryRoute.Cold;
        }

        // A cold mutant is decided by the whole suite, which the suite fingerprint already checks. Its covering tests
        // are whichever touched a static constructor first, which moves from run to run (lunr: 53 of 105 reused
        // survivors lost between two identical runs), so they don't key it.
        string[] coldCovering = [CoverageMap.Sentinel + "\0cold"];

        // Either way, the mutant's own member is part of what decided it (RunHistory.Covering).
        uint CoveringOf(Mutant m)
        {
            var k = TargetIndexOf(targets, m.Id);
            return RunHistory.Covering(routeOf.GetValueOrDefault(m.Id) == HistoryRoute.Cold
                ? coldCovering
                : (coverage.Map.GetValueOrDefault(m.Id) ?? [])
                    .Select(u => u == CoverageMap.Sentinel
                        ? u + "\0" + AllCodeOf(k)
                        : coverage.Names.NameOf(u) + "\0" + CodeOf(k, coverage.Names.NameOf(u))), m.MemberHash);
        }

        var reuse = history is not null && plan.Reuse
            ? ReuseFromHistory(history, warmCovered, cold, routeOf, CoveringOf, historyHost, SuiteOf, plan.TimeoutSec,
                SetupOf, ledger, ui)
            : null;
        if (reuse is { Reused.Count: > 0 })
        {
            // A reused mutant doesn't run, so it is neither warm-first nor off-flow this run: the cold-tail estimate,
            // the report's notes and the trace count only what runs.
            warmFirst.RemoveAll(m => reuse.Reused.Contains(m.Id));
            offFlow.RemoveAll(m => reuse.Reused.Contains(m.Id));
        }
        // Warm kills the history already saw on the same test (#502): a repeat needs no clean replay (#568), and
        // one read twice (off-flow, warm-first) no second reading.
        var readTwice = offFlow.Concat(warmFirst).Select(m => m.Id).ToHashSet();
        var killsSeenBefore = history is not null && plan.Reuse
            ? warmCovered.Where(m => history.Keys.TryGetValue(m.Id, out var key)
                    && history.File.Entries.TryGetValue(key, out var e) && !history.File.RecheckTurn(key, e)
                    && history.File.CanTrustKill(e, CoveringOf(m), routeOf[m.Id], historyHost, SuiteOf(m), SetupOf(m)))
                .Select(m => m.Id).ToHashSet()
            : [];
        var trustedKills = killsSeenBefore.Where(readTwice.Contains).ToHashSet();
        // Warm mutants last run saw survive: a kill now is read again in a fresh worker (#519). Off-flow and
        // warm-first kills are read twice already.
        var survivedLastRun = history is not null
            ? warmCovered.Where(m => !readTwice.Contains(m.Id) && history.Keys.TryGetValue(m.Id, out var key)
                    && history.File.Entries.TryGetValue(key, out var e)
                    && RunHistory.SurvivedLastRun(e, CoveringOf(m), routeOf[m.Id], historyHost, SetupOf(m)))
                .Select(m => m.Id).ToHashSet()
            : [];

        // Warm mutants the history saw killed under the same code and tests: a survivor now is read again in a fresh
        // worker (#611). Warm-first survivors go on to a cold run anyway. A first-touch mutant left warm past the reroute
        // budget is matched on its first-touch mark, since its covering tests move between runs.
        uint ColdCoveringOf(Mutant m) => RunHistory.Covering(coldCovering, m.MemberHash);

        var killedLastRun = history is not null
            ? warmCovered.Where(m => !warmFirstRouted.Contains(m.Id) && history.Keys.TryGetValue(m.Id, out var key)
                    && history.File.Entries.TryGetValue(key, out var e)
                    && RunHistory.KilledLastRun(e, CoveringOf(m), routeOf[m.Id], ColdCoveringOf(m), SuiteOf(m),
                        historyHost, SetupOf(m),
                        firstTouch.AllFirstTouch.Contains(m.Id) || markedFirstTouch.Contains(m.Id)
                            ? FirstTouchKeyOf(m)
                            : null))
                .Select(m => m.Id).ToHashSet()
            : [];

        // Everything the cold phase will run. It stays open through the warm sweep, because a
        // warm-first mutant only joins it by surviving there.
        var coldQueue = Channel.CreateUnbounded<Mutant>();
        foreach (var m in cold)
        {
            coldQueue.Writer.TryWrite(m);
        }

        // 3. Warm phase: coverage-filtered, sharded across N workers (see WarmSweep).
        var sweep = new WarmSweep(
            pool,
            ui,
            coverage,
            warmCovered,
            plan.TimeoutSec,
            baseline.SuiteWallMs,
            abort.Token,
            ledger,
            confirmCold: (warmFirst.Select(m => m.Id).ToHashSet(), coldQueue.Writer),
            rereadKills: offFlow.Select(m => m.Id).ToHashSet(),
            knownKillers: knownKillers,
            trustedKills: trustedKills,
            survivedLastRun: survivedLastRun,
            replayTrusted: killsSeenBefore,
            killedLastRun: killedLastRun);
        // The prediction's second term, said out loud (#326). It is measured per run, so it is
        // the one budget input that varies with the machine the coverage pass happened to land
        // on — and a term nobody can see is a term nobody can check against what reruns cost.
        // Printed even at ZERO, because zero is a reading and not an absence: a suite that runs
        // its cases in parallel sums past its own wall and clamps here, and a suite that measured
        // no cases has no term to compute at all. Suppressing the line makes both of those
        // indistinguishable from a run that never reported the term — the one thing a term
        // printed so it can be checked must not be.
        var perTestWhy = coverage.CaseMs.Count == 0 ? " — no measured cases, so no term to derive"
            : sweep.PerTestMs > 0 ? ""
                : " — clamped: the measured cases already sum past the wall (a suite running them in parallel)";
        ui.Note($"  budget    : + {sweep.PerTestMs:F2} ms/test of dispatch in the prediction "
            + $"(coverage pass: {baseline.SuiteWallMs:F0} ms wall over {coverage.CaseMs.Count} measured cases){perTestWhy}");
        if (sweep.OverCeiling is { Count: > 0 } slow)
        {
            ui.Note($"  budget    : {slow.Count} test(s) measured too slow for the {plan.TimeoutSec}s --timeout ceiling "
                + $"(slowest {slow[0].Ms / 1000:F1}s, {coverage.Names.NameOf(slow[0].Uid)}); the ceiling is raised to 2× "
                + "their measured cost for the mutants they cover, so a slow test is not mistaken for a hang");
        }

        // The cold tail is the part of a run with the least to show for itself: N full-suite
        // subprocesses, no per-test progress, and — when one hangs — a wait measured in tens of
        // seconds while the mutant counter sits still. Say up front what it is going to cost, so a
        // slow tail reads as expected rather than as the hang it was reported as on Polly.
        if (cold.Count + warmFirst.Count > 0)
        {
            // Two shapes of tail, and the difference is worth saying: where a killed mutant stops at
            // its first failing test, the deadline is the worst case rather than the expected one.
            // Two ways to get there — our own bailing cold worker, or a bare exec whose runner
            // accepts a fail-fast option — and only the worker also carries the stall guard.
            var hostInfo = TestHostRegistry.Info(effHost);
            // The exec's fail-fast only applies where the bare exec is what runs: a ColdViaWorker
            // host launches our own worker instead, whatever the test directory happens to carry.
            var execBails = !hostInfo.ColdViaWorker && TestHostRegistry.ColdExecBailArgs(testDir).Length > 0;
            var stops = hostInfo.ColdWorkerBails || execBails
                ? "stops at first failure · "
                    + (hostInfo.ColdWorkerBails && coldBudget.StallMs > 0
                        ? $"{coldBudget.StallMs / 1000}s stall guard, "
                        : "")
                : "";
            ui.Note($"  {cold.Count} cold full-suite run(s){(warmFirst.Count > 0 ? $", plus any of {warmFirst.Count} warm-first survivors" : "")}, up to {plan.ColdSlots} at a time as CPU and memory allow: ~{coldBudget.EstimatedRunMs / 1000.0:F1}s each" +
                    $" · {stops}{coldBudget.DeadlineMs / 1000}s deadline, {coldBudget.HardKillMs / 1000}s hard kill");
        }

        // The tests the warm time goes to (#573), last before the sweep so the live dashboard keeps it in view.
        if (WarmTimeShare.Note(sweep.TimeShareByClass(coverage), coverage.Names) is { } slowTests)
        {
            ui.Note(slowTests);
        }
        // And what memory holds the lanes to (#609), where it holds them down or could, with the class last run found
        // growing them.
        if (memory.Note() is { } memoryNote)
        {
            ui.Note(memoryNote);
        }

        if (run is not null)
        {
            RunTrace.Event(run, "run.config",
                RunTrace.Field("requested_host", plan.Host ?? "auto"),
                RunTrace.Field("effective_host", baseline.WorkerHost ?? effHost),
                RunTrace.Field("lanes", plan.Workers),
                RunTrace.Field("lanes_target", growth?.Target ?? plan.Workers),
                RunTrace.Field("coverage_cpu_ms", baseline.SuiteCpu.TotalMilliseconds),
                RunTrace.Field("coverage_worker_peak_bytes", baseline.WorkerPeakBytes),
                RunTrace.Field("memory_limit_bytes", memory.LimitBytes),
                RunTrace.Field("memory_lane_bytes", memory.LaneBytes),
                RunTrace.Field("memory_cold_bytes", memory.ColdBytes),
                RunTrace.Field("memory_heaviest_class", memory.Remembered?.Heaviest ?? ""),
                RunTrace.Field("memory_lanes_requested", memory.Requested),
                RunTrace.Field("cold_slots", plan.ColdSlots),
                RunTrace.Field("timeout_s", plan.TimeoutSec),
                RunTrace.Field("per_test_ms", sweep.PerTestMs),
                RunTrace.Field("suite_wall_ms", baseline.SuiteWallMs),
                RunTrace.Field("cold_estimate_ms", coldBudget.EstimatedRunMs),
                RunTrace.Field("cold_deadline_ms", coldBudget.DeadlineMs),
                RunTrace.Field("cold_hard_kill_ms", coldBudget.HardKillMs),
                RunTrace.Field("cold_stall_ms", coldBudget.StallMs),
                RunTrace.Field("warm_mutants", warmCovered.Count),
                RunTrace.Field("no_coverage_mutants", noCoverage),
                RunTrace.Field("reused_survivors", reuse?.Survivors ?? 0),
                RunTrace.Field("reused_kills", reuse?.Kills ?? 0),
                RunTrace.Field("reused_hangs", reuse?.Hangs ?? 0),
                RunTrace.Field("cold_mutants", cold.Count),
                RunTrace.Field("warm_first_mutants", warmFirst.Count),
                RunTrace.Field("off_flow_mutants", offFlow.Count));
        }

        ui.SweepStarted(warmCovered.Count, noCoverage, cold.Count, coldBudget.HardKillMs,
            new SweepEta(sweep.PredictedCosts(), cold.Count, coldBudget.EstimatedRunMs, plan.ColdSlots));
        // 4. Cold phase: launched NOW so the subprocesses (JIT + full-suite runs, seconds
        // each) overlap the warm phase instead of trailing it serially. They share nothing
        // with the warm pool but CPU, and ColdAdmission keeps that from becoming a false hang.
        // The sweep whose lanes cold admission makes room for: this one, then the audit's (#609). None between them,
        // which reserves every planned lane until the audit's start.
        var laneSweep = new StrongBox<WarmSweep?>(sweep);
        var coldAdmission = ColdAdmission.ForMachine(pool.Cpu, plan.Workers, memory,
            () => laneSweep.Value?.Lanes ?? new LaneCount(0, 0));
        Func<Mutant, string> route = m => VerdictReason.ColdRoute(m.MethodName == ".cctor", m.IsStaticInit,
            coverage.Map.TryGetValue(m.Id, out var u) && u.Contains(CoverageMap.Sentinel), m.IsLazyInit);
        var coldPhase = RunTrace.Phase(run, "cold");
        // A known killer is tried alone only where a cold run costs well over the fresh worker that tries it: about
        // three worker starts (its own, the unmutated check's share, the run), and a miss pays for both. Kevlar's cold
        // runs are ~22 s against 0.2 s starts and 71 of 72 hit; Cake's are 2 s against 0.26 s and half missed, so
        // trying there cost CPU the warm lanes needed.
        var freshPays = coldBudget.EstimatedRunMs >= KnownKillerPayoff * pool.FirstReadyMs;
        // The cold probe is held to a higher bar (ColdProbePlan.PayoffStarts): it spends more workers than a known
        // killer and misses more often, and every miss delays the cold run that decides.
        var probePays = coldBudget.EstimatedRunMs >= ColdProbePayoff * pool.FirstReadyMs;
        var aloneKillers = history is not null && freshPays
            ? history.AloneKillers()
            : new Dictionary<int, string[]>();
        // The tests that cover each declaring type, for the cold probe: a cold mutant's own coverage is usually only
        // "*", since static initialization runs before any test, but the tests that reach its type's members are the
        // ones likeliest to see what that initialization set up.
        var probeTests = ColdProbeEnabled && probePays
            ? warm.Concat(cold)
                .GroupBy(m => m.DeclaringType, StringComparer.Ordinal)
                .ToDictionary(
                    g => g.Key,
                    g => g.SelectMany(m => coverage.Map.GetValueOrDefault(m.Id) ?? [])
                        .Where(u => u != CoverageMap.Sentinel)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray(),
                    StringComparer.Ordinal)
            : null;
        // A survivor last run is likely one again, and the probe can only spend a worker to learn nothing about it.
        bool SurvivedLastRun(Mutant m) => history is not null && history.Keys.TryGetValue(m.Id, out var key)
            && history.File.Entries.TryGetValue(key, out var e) && e.Verdict == HistoryVerdict.Survived;

        // Which fresh-worker try a cold mutant gets, if any. Decided before the try waits for a probe slot, so a
        // mutant that gets none goes straight on to its cold run instead of queueing behind the probes.
        Func<Mutant, Activity?, Func<Task<FreshKill?>>?>? freshKill = aloneKillers.Count == 0 && probeTests is null
            ? null
            : (m, span) =>
            {
                if (aloneKillers.TryGetValue(m.Id, out var uids))
                {
                    return async () => await sweep.TryKnownKillerAsync(m, uids, span, coldBudget) is { } known
                        ? new FreshKill(known.Uid, known.Detail, "last run's killer")
                        : null;
                }
                if (probeTests is null)
                {
                    return null;
                }
                if (SurvivedLastRun(m))
                {
                    span?.SetTag("probe", "survived last run");
                    return null;
                }
                // A warm-first survivor already passed its covering tests; the probe would mostly
                // rerun them to learn nothing, and its misses would shelve the probe for the rest.
                if (warmFirstRouted.Contains(m.Id))
                {
                    span?.SetTag("probe", "warm-first");
                    return null;
                }
                var typeTests = probeTests.GetValueOrDefault(m.DeclaringType) ?? [];
                if (!sweep.ProbeOpen(typeTests, span))
                {
                    return null;
                }
                return async () => await sweep.ProbeColdAsync(m, typeTests, span, coldBudget) is { } probed
                    ? new FreshKill(probed.Uid, probed.Detail, "a likely killer")
                    : null;
            };
        var coldTask = EndsPhase(RunColdPhaseAsync(coldQueue.Reader, ui, pool, effHost, tests, testDir, plan.Selection, baseline.Passed,
            plan.ColdSlots, coldAdmission, coldBudget, ledger, route, abort.Token, trace: coldPhase, freshKill: freshKill,
            uidOfPrinted: name => coverage.Names.ResolvePrinted(name) is [var only] ? only : null), coldPhase);

        var warmPhase = RunTrace.Phase(run, "warm");
        sweep.TracePhase = warmPhase;
        sweep.LaneCeilingBytes = memory.LaneCeilingBytes;
        try
        {
            await sweep.RunAsync(
                plan.Workers,
                growth is null ? null : growth with { ColdRunsLive = () => coldAdmission.Active });
        }
        finally
        {
            coldQueue.Writer.Complete();
            warmPhase?.Stop();
            laneSweep.Value = null;
        }
        var tWarm = sw.Elapsed;
        // The class that grew the lanes (#609), now measured; the history keeps it for the next run's sizing.
        if (sweep.Memory.Note() is { } laneMemory)
        {
            ui.Note(laneMemory);
        }

        // 4b. Isolation audit (#170): re-decide a slice of the warm verdicts in a second pass
        // whose lane composition differs, and diff. Runs before WarmPhaseDone so it still
        // overlaps the cold subprocesses. Its own cost is a separate phase row — folding it into
        // "warm" would misreport the per-mutant rate the warm lanes actually achieved.
        //
        // Warm-first mutants sit out the audit: the verdict a warm reading would be compared with
        // may be a cold run that replayed "*", or not decided yet, and neither says anything about
        // lane composition.
        var warmFirstIds = warmFirst.Select(m => m.Id).ToHashSet();
        var (audit, auditRecycles) = await RunIsolationAuditAsync(
            pool,
            ui,
            coverage,
            warmCovered.Where(m => !warmFirstIds.Contains(m.Id)).ToList(),
            plan,
            baseline.SuiteWallMs,
            ledger,
            abort.Token,
            run,
            memory.LaneCeilingBytes,
            laneSweep);
        var tAudit = sw.Elapsed - tWarm;

        coldAdmission.WarmFinished();
        ui.WarmPhaseDone();
        var coldOutcome = await coldTask;
        if (sweep.SurvivorRechecks > 0)
        {
            ui.Note($"  history   : {sweep.SurvivorRechecks} kill(s) of last run's survivors read again in a fresh worker; "
                + $"{sweep.SurvivorKillsOverturned} survived there, a kill a lane's leftovers caused");
        }
        if (sweep.KillRechecks > 0)
        {
            ui.Note($"  history   : {sweep.KillRechecks} survivor(s) of last run's kills read again in a fresh worker; "
                + $"{sweep.KillRechecksOverturned} killed there, a survivor a cache in the warm worker hid"
                + (sweep.KillRechecksToCold > 0
                    ? $"; {sweep.KillRechecksToCold} failed there with nothing to vouch for the kill (a test that also fails "
                    + "alone with no mutant active, no named test, a timeout or no answer), so a cold full-suite run decides them"
                    : ""));
        }
        if (sweep.CleanReplays > 0)
        {
            ui.Note($"  replay    : {sweep.CleanReplays} kill(s) replayed their failing test with no mutant active in the "
                + $"same worker ({sweep.CleanReplayMs / 1000.0:0.0}s of lane time)"
                + (sweep.CleanReplayFails > 0
                    ? $"; {sweep.CleanReplayFails} failed there too, so the worker was replaced and the mutant re-decided "
                    + $"in a fresh one, where {sweep.CleanReplayOverturned} survived (kills an earlier mutant's leftovers caused)"
                    : "")
                + (sweep.CleanReplayRecycles > 0
                    ? $"; {sweep.CleanReplayRecycles} worker(s) replaced after a mutant left its own killer failing"
                    : "")
                + (sweep.CleanReplayUnreplayable > 0
                    ? $"; {sweep.CleanReplayUnreplayable} test(s) failed run twice alone with no mutant active, so their "
                    + "kills were not replayed"
                    : ""));
        }
        if (sweep.CleanReplaysTrusted > 0)
        {
            ui.Note(
                $"  history   : {sweep.CleanReplaysTrusted} kill(s) not replayed: the same test killed them last run");
        }
        if (sweep.KillsTrusted > 0)
        {
            ui.Note($"  history   : {sweep.KillsTrusted} kill(s) not read a second time in a fresh worker: the same test killed "
                + "them last run");
        }
        if (sweep.KnownKills + sweep.KnownKillMisses > 0)
        {
            ui.Note($"  history   : {sweep.KnownKills} cold mutant(s) killed by last run's killer alone, without a full-suite run"
                + (sweep.KnownKillMisses > 0 ? $"; {sweep.KnownKillMisses} not, so the suite decided them" : ""));
        }
        if (sweep.ProbeKills + sweep.ProbeMisses > 0)
        {
            ui.Note($"  cold probe: {sweep.ProbeKills} cold mutant(s) killed by a likely killer alone in a fresh worker, "
                + "without a full-suite run"
                + (sweep.ProbeMisses > 0 ? $"; {sweep.ProbeMisses} not, so the suite decided them" : "")
                + (sweep.ProbeShelved > 0 ? $"; {sweep.ProbeShelved} not tried, since most tries had missed" : ""));
        }
        if (sweep.KnownKillersUntrusted > 0)
        {
            ui.Note($"  killers   : {sweep.KnownKillersUntrusted} test(s) fail alone with no mutant active, so their failures "
                + "in a fresh worker decided nothing");
        }

        // 4c. Kills that name a snapshot file may be another process's doing. Everything that could
        // have collided has finished, so decide them again (see SnapshotFiles).
        await RecheckSnapshotKillsAsync(sweep, coldOutcome, pool, ui, coverage, plan, baseline.SuiteWallMs, baseline.Passed,
            effHost, tests, testDir, coldAdmission, coldBudget, ledger, route, sw.Elapsed, warmFirstIds,
            offFlow.Select(m => m.Id).ToHashSet(), warmCovered, cold, abort.Token, run);
        if (SnapshotFiles.RecheckEnabled && SnapshotFiles.RemoveLeftovers(
                snapshotRoot,
                snapshotsBefore) is > 0 and var removed)
        {
            ui.Note($"  snapshots : removed {removed} .received. file(s) this run left beside the tests");
        }
        sw.Stop();
        await ui.SweepDone();

        // 5. Report. An aborted run still reports (and writes the HTML/JSON for) whatever
        // was scored before the Ctrl-C — partial results beat no results.
        using var reportPhase = RunTrace.Phase(run, "report");
        // A warm-first mutant that passed warm went on to a cold full-suite run, whose verdict doesn't depend on the lane,
        // and a reused warm-first verdict was decided the same way in the run it came from.
        var outcome = ledger.Snapshot(catalog) with
        {
            FirstTouchLeftWarm = firstTouch.LeftWarm
                .Where(id => !coldOutcome.Ran.ContainsKey(id)
                    && !(reuse?.Reused.Contains(id) == true && routeOf.GetValueOrDefault(id) == HistoryRoute.WarmFirst))
                .ToHashSet(),
        };
        var stats = sweep.Stats();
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
            run.SetTag("cold_runs", cold.Count + sweep.ColdConfirmations + sweep.KillRechecksToCold);
            run.SetTag("lanes_max", sweep.LanesMax);
            run.SetTag("cold_stalled", coldOutcome.Stalled);
            run.SetTag("cold_deadline", coldOutcome.Deadline);
            run.SetTag("cold_bail_rechecks", coldOutcome.BailRechecks);
            run.SetTag("cold_count_confirmed", coldOutcome.CountConfirmed);
            run.SetTag("known_kills", sweep.KnownKills);
            run.SetTag("known_kill_misses", sweep.KnownKillMisses);
            run.SetTag("probe_kills", sweep.ProbeKills);
            run.SetTag("probe_misses", sweep.ProbeMisses);
            run.SetTag("probe_shelved", sweep.ProbeShelved);
            run.SetTag("untrusted_killers", sweep.KnownKillersUntrusted);
        }

        // The re-checked slice against what the history said of it (#502): each disagreement is a reuse that would have
        // been wrong, and the history counts it as a flip, so that mutant isn't reused again.
        ReuseSummary? reuseSummary = null;
        if (reuse is not null)
        {
            var disagreed = reuse.Rechecked.Count(kv => outcome.Verdicts.GetValueOrDefault(kv.Key).Status is var s
                && s != MutantStatus.Pending
                && (s == MutantStatus.Survived) != (kv.Value == HistoryVerdict.Survived));
            reuseSummary = new ReuseSummary(
                reuse.Survivors,
                reuse.Kills,
                reuse.Hangs,
                reuse.Rechecked.Count,
                disagreed);
            if (reuse.Rechecked.Count > 0)
            {
                ui.Note($"  history   : re-checked {reuse.Rechecked.Count} reusable verdict(s) this run: "
                    + (disagreed == 0
                        ? "all agreed with the history"
                        : $"{disagreed} disagreed, and won't be reused again"));
            }
            run?.SetTag("reuse_rechecked", reuse.Rechecked.Count);
            run?.SetTag("reuse_disagreed", disagreed);
        }

        var historySource = history is null
            ? null
            : new HistorySource(history.Commit, RunHistory.EngineVersion, historyHost, suiteNames, plan.TimeoutSec,
                historySetup);
        var observedVerdicts = history is null
            ? null
            : ObserveVerdicts(history, catalog, outcome, coverage.Names, routeOf, CoveringOf, sweep.KnownKillerMissed,
                reuse?.Reused ?? [],
                FirstTouchMarkOf,
                sweep.KillRecheckCold.Keys.ToHashSet(),
                ColdCoveringOf);
        if (history is not null)
        {
            NoteChangedVerdicts(ui, history, observedVerdicts!, historySource!);
        }

        var exitCode = Report(ui, outcome, new ReportContext(
            plan, coverage.Map, stats, warmCovered, cold.Count + sweep.ColdConfirmations + sweep.KillRechecksToCold,
            displayName,
            new PhaseTimes(tBuild, tCoverage, tWarm, sw.Elapsed, tAudit),
            Aborted: abort.Aborted, Audit: audit, FirstTouch: firstTouch, Cold: coldOutcome,
            Recovery: recovery, Binds: pool.Binds, AuditRecycles: auditRecycles, WarmFirst: warmFirst,
            OffFlow: offFlow, Reuse: reuseSummary, Linked: linked,
            RecheckSkippedS: baseline.RecheckSkipped && !firstTouch.Ran ? baseline.SuiteWallMs / 1000 : 0,
            TargetOf: targets.Count > 1 ? m => targets[TargetIndexOf(targets, m.Id)].TargetFileName : null));
        if (targets.Count > 1)
        {
            ReportTargets(ui, targets, outcome);
        }
        if (history is not null)
        {
            var recheckObserved = ObserveRecheck(testBuild, firstTouch, recheckUnanswered, history.Keys, historyHost,
                historySetup);
            var memoryObserved = MemoryRecord.Observe(historySetup, sweep.Memory, memoryRemembered,
                baseline.FirstPassPeakBytes, pool.Cpu.LargestColdBytes, RunHistory.Today);
            // Each target's observations into its own file, in the run's order, which is path order, so two runs never
            // wait on each other's locks in opposite orders (ADR 0002). What the run learned of its suite (the second
            // unmutated pass, the memory it measured) goes into every one of them.
            for (var k = 0; k < targets.Count; k++)
            {
                var owned = catalog.Where(m => TargetIndexOf(targets, m.Id) == k).Select(m => m.Id).ToHashSet();
                SaveHistory(ui, history with { Path = plan.HistoryPaths![k] },
                    observedVerdicts!.Where(kv => owned.Contains(kv.Value.Mutant.Id))
                        .ToDictionary(kv => kv.Key, kv => kv.Value),
                    historySource! with { Suite = suiteNamesOf[k], Setup = setups[k] },
                    recheckObserved,
                    FirstTouchKeyOf,
                    // A reused verdict isn't observed, but a first-touch mark this run found for it is kept all the same.
                    catalog.Where(m => owned.Contains(m.Id) && reuse?.Reused.Contains(m.Id) == true
                            && history.Keys.ContainsKey(m.Id))
                        .Select(m => (Key: history.Keys[m.Id], Mark: FirstTouchMarkOf(m)))
                        .Where(x => x.Mark is not null)
                        .ToDictionary(x => x.Key, x => x.Mark!.Value),
                    memoryObserved);
            }
        }
        return exitCode;
    }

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
    private static void ReportTargets(RunUi ui, IReadOnlyList<BuiltTarget> targets, RunOutcome outcome)
    {
        var width = targets.Max(t => t.TargetFileName.Length);
        for (var k = 0; k < targets.Count; k++)
        {
            var mine = outcome.Catalog.Where(m => TargetIndexOf(targets, m.Id) == k).ToList();
            var o = RunOutcome.From(mine, outcome.Verdicts);
            ui.Report($"  target    {targets[k].TargetFileName.PadRight(width)}  {o.Scored} mutants · {o.Killed} killed · "
                + $"{o.Survived} survived · {o.NoCoverage} no-cover"
                + (o.Pending > 0 ? $" · {o.Pending} pending" : "")
                + (o.Killed + o.Survived > 0 ? $" · {o.Score:F1}% covered" : ""));
        }
    }

    /// <summary>How many fresh-worker starts a cold run has to cost before a known killer is tried alone (#501).
    /// MUTATO_KNOWN_KILLER_PAYOFF overrides it, for fixtures whose whole suite runs in a second; never a real run's
    /// setting.</summary>
    private static readonly double KnownKillerPayoff =
        double.TryParse(Environment.GetEnvironmentVariable("MUTATO_KNOWN_KILLER_PAYOFF"), System
            .Globalization
            .NumberStyles
            .Float,
            System.Globalization.CultureInfo.InvariantCulture, out var payoff) ? payoff : 12;

    /// <summary>How many fresh-worker starts a cold run has to cost before the cold probe tries it
    /// (<see cref="ColdProbePlan.PayoffStarts"/>). MUTATO_COLD_PROBE_PAYOFF overrides it, for fixtures whose whole suite
    /// runs in a second; never a real run's setting.</summary>
    private static readonly double ColdProbePayoff =
        double.TryParse(Environment.GetEnvironmentVariable("MUTATO_COLD_PROBE_PAYOFF"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
            out var payoff) ? payoff : ColdProbePlan.PayoffStarts;

    /// <summary>The cold probe (<see cref="WarmSweep.ProbeColdAsync"/>): on by default where a cold run is worth
    /// <see cref="ColdProbePayoff"/> worker starts. MUTATO_COLD_PROBE=0 turns it off, to compare against or to rule
    /// it out.</summary>
    private static readonly bool ColdProbeEnabled = Environment.GetEnvironmentVariable("MUTATO_COLD_PROBE") != "0";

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
                && coverage.Names.Resolve(name) is { Length: > 0 } uids)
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
    /// is compared with the history when the run ends.</summary>
    private static ReuseOutcome ReuseFromHistory(LoadedHistory history, List<Mutant> warmCovered, List<Mutant> cold,
        IReadOnlyDictionary<int, HistoryRoute> routeOf, Func<Mutant, uint> coveringOf, string host,
        Func<Mutant, uint> suiteOf, int timeoutSec, Func<Mutant, string> setupOf, VerdictLedger ledger, RunUi ui)
    {
        var reused = new HashSet<int>();
        var rechecked = new Dictionary<int, HistoryVerdict>();
        int survivors = 0, kills = 0, hangs = 0, due = 0, oldest = 0;
        var today = RunHistory.Today;
        foreach (var m in warmCovered.Concat(cold))
        {
            if (!history.Keys.TryGetValue(m.Id, out var key) || !history.File.Entries.TryGetValue(key, out var e)
                || !history.File.CanReuse(e, coveringOf(m), routeOf[m.Id], host, suiteOf(m), timeoutSec, setupOf(m)))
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
        return new RecheckObservation(b, RunHistory.EngineVersion, host, setup, a, firstTouch);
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
        Func<Mutant, uint?> firstTouchOf, IReadOnlySet<int> wentCold, Func<Mutant, uint> coldCoveringOf)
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
                uint? killer = v.KilledBy is { } uid && (WarmSweep.CleanReplayOn || route != HistoryRoute.Warm)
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
                && RunHistory.IsFlip(before, kv.Value.Entry with { Source = source }))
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
        RecheckObservation? recheck, Func<Mutant, uint> firstTouchKeyOf, IReadOnlyDictionary<ulong, uint> reusedMarks,
        MemoryRecord memory)
    {
        try
        {
            if (HistoryStore.Save(history.Path, observed.ToDictionary(kv => kv.Key, kv => kv.Value.Entry), source,
                    Console.Error, recheck,
                    observed.ToDictionary(kv => kv.Key, kv => firstTouchKeyOf(kv.Value.Mutant)), reusedMarks, memory) is { } next)
            {
                // Through the UI's report tail, so an interactive run files it with the run's other notes.
                ui.Report($"  history   {next.Entries.Count} mutant(s) → {HistoryStore.Display(history.Path)}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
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

    private static async Task RecheckSnapshotKillsAsync(WarmSweep sweep, ColdPhaseOutcome coldOutcome, WorkerPool pool,
        RunUi ui, CoverageData coverage, RunPlan plan, double suiteWallMs, int baselinePassed, string effHost, string tests, string testDir,
        ColdAdmission admission, ColdBudget budget, VerdictLedger ledger, Func<Mutant, string> route, TimeSpan runSoFar,
        IReadOnlySet<int> warmFirstIds, IReadOnlySet<int> offFlowIds, IReadOnlyList<Mutant> warmCovered,
        IReadOnlyList<Mutant> coldMutants, CancellationToken abort, Activity? run)
    {
        var warm = sweep.SnapshotKills.OrderBy(k => k.M.Id).ToList();
        var cold = coldOutcome.SnapshotKills.OrderBy(k => k.M.Id).ToList();
        if (!SnapshotFiles.RecheckEnabled || abort.IsCancellationRequested || warm.Count + cold.Count == 0)
        {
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
        await RecheckSnapshotSurvivorsAsync(sweep, [.. warm, .. cold], settledAlone, warmCovered, coldMutants, coverage,
            plan, budget, ledger, route, coldLimit, ui, abort);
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
    /// survivor runs every snapshot test in a fresh worker, one mutant at a time, and stops at
    /// <paramref name="limit"/> like the cold kills above.
    /// </para>
    /// </summary>
    private static async Task RecheckSnapshotSurvivorsAsync(WarmSweep sweep, IReadOnlyList<SnapshotKill> kills,
        IReadOnlySet<int> settledAlone, IReadOnlyList<Mutant> warmCovered, IReadOnlyList<Mutant> coldMutants,
        CoverageData coverage, RunPlan plan, ColdBudget budget, VerdictLedger ledger, Func<Mutant, string> route,
        TimeSpan limit, RunUi ui, CancellationToken abort)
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

        var warm = warmCovered
            .Where(m => Open(m) && !OutsideTests(m) && coverage.Map[m.Id].Any(files.ContainsKey))
            .ToList();
        var cold = coldMutants.Concat(warmCovered.Where(OutsideTests)).Where(Open).ToList();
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
        foreach (var m in cold)
        {
            if (abort.IsCancellationRequested || t.Elapsed > limit)
            {
                left++;
                continue;
            }

            if (await sweep.FailsFreshAsync(m, everyTest, budget) is { } hit)
            {
                ledger.Record(
                    m.Id,
                    MutantStatus.Killed,
                    killedBy: hit.Uid,
                    reason: $"{why(m)}: {hit.Uid} failed alone");
                killed++;
            }
        }

        ui.Note($"  snapshots : {warmRuns.Count + cold.Count - left} survivor(s) ran their snapshot tests again alone; "
            + $"{killed} failed there, so a collision had passed them ({t.Elapsed.TotalSeconds:F1}s)"
            + (left > 0 ? $"; {left} cold survivor(s) kept their reading, past the {limit.TotalSeconds:F0}s limit" : "")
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
    private sealed record RunPlan(
        MutationConfig Config,
        BuildTooling Bt,
        string Project,
        IReadOnlyList<string> Projects,
        IReadOnlyList<string>? HistoryPaths,
        string? Tests,
        string? TestsProject,
        string? Target,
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
        /// <summary>The score the verdict and the gate read (#575): --threshold-basis, else thresholds.basis.</summary>
        ScoreBasis ThresholdBasis,
        /// <summary>The first target's run history file (#501), or null under --no-history.</summary>
        string? HistoryPath,
        /// <summary>Take survivors from the history when their code and covering tests are unchanged (#502).</summary>
        bool Reuse,
        /// <summary>Weave the await guard (#540): on unless --no-await-guard or config await-guard: false.</summary>
        bool AwaitGuard)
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
        };
    }

    private static RunPlan? ResolvePlan(MutateOptions opts)
    {
        // --timeout default: the warm-phase per-mutant budget ceiling, in seconds.
        const int DefaultTimeoutSec = 10;

        // Config: .mutato/config.json, the legacy ./mutation-config.json, or --config
        // <file> (format by extension). CLI flags override it.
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
        if (!ScoreBases.TryParse(opts.ThresholdBasis ?? config.Thresholds?.Basis, out var thresholdBasis))
        {
            SetupLog.Refuse(
                $"threshold basis must be 'covered' or 'all', got '{opts.ThresholdBasis ?? config.Thresholds?.Basis}'");
            return null;
        }

        // A flag replaces the config's list, as a flag replaces any config value (ADR 0002).
        var projects = opts.Project ?? config.Project;
        var project = projects?.FirstOrDefault();
        var tests = opts.Tests ?? config.Tests;
        var testsProject = opts.TestsProject ?? config.TestsProject;

        // Zero-config first run: nothing specified anywhere → discover a target/test pair.
        if (project is null && tests is null && testsProject is null)
        {
            if (ProjectDiscovery.Discover(cwd, Console.Error) is { } pair)
            {
                project = pair.Project;
                projects = [project];
                testsProject = pair.TestsProject;
                SetupLog.Fact(SetupFact.Discovered,
                    $"  discovered: {Path.GetRelativePath(cwd, project)}  " +
                    $"(tests: {Path.GetRelativePath(cwd, testsProject)})",
                    "target and tests discovered");
            }
        }
        // --tests-project alone (e.g. the hooks package's /t:Mutate target): the target is
        // the test project's single non-test ProjectReference.
        else if (project is null && testsProject is not null
            && ProjectDiscovery.TargetForTests(Path.GetFullPath(testsProject)) is { } derived)
        {
            project = derived;
            projects = [project];
            SetupLog.Fact(SetupFact.Discovered,
                $"  target: {Path.GetRelativePath(cwd, project)} (from {Path.GetFileName(testsProject)})",
                $"target found from {Path.GetFileName(testsProject)}");
        }

        if (project is null || (tests is null && testsProject is null))
        {
            SetupLog.Refuse(
                "no project/tests resolved — pass --project with --tests/--tests-project, add a "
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
        if (targets.Count > 1 && (SeveralTargetsProblem(targets, tests,
                    testsProject is null ? null : PathCanon.Full(testsProject), opts.Target)
                ?? SharedHistoryProblem(targets, opts.NoHistory ? null : opts.History ?? config.History)) is { } problem)
        {
            SetupLog.Refuse(problem);
            return null;
        }
        bool numericLiterals = opts.NumericLiterals || (config.NumericLiterals ?? false);
        bool dataDetail = opts.DataDetail || (config.DataDetail ?? false);
        IReadOnlySet<GatedOperator> gated = new (bool On, GatedOperator Op)[]
        {
            (opts.CollectionLiterals || (config.CollectionLiterals ?? false), GatedOperator.CollectionLiterals),
            (opts.PatternConstants || (config.PatternConstants ?? false), GatedOperator.PatternConstants),
            (opts.ForceConditionals || (config.ForceConditionals ?? false), GatedOperator.ForceConditionals),
            (opts.OptionDefaults || (config.OptionDefaults ?? false), GatedOperator.OptionDefaults),
            (opts.BlankPredicates || (config.BlankPredicates ?? false), GatedOperator.BlankPredicates),
            (opts.GuardRemoval || (config.GuardRemoval ?? false), GatedOperator.GuardRemoval),
            (opts.AssignmentRemoval || (config.AssignmentRemoval ?? false), GatedOperator.AssignmentRemoval),
            (opts.CallRemoval || (config.CallRemoval ?? false), GatedOperator.CallRemoval),
            (opts.LinqUnwrap || (config.LinqUnwrap ?? false), GatedOperator.LinqUnwrap),
            (opts.MathMethods || (config.MathMethods ?? false), GatedOperator.MathMethods),
            (opts.DateTimeUnits || (config.DateTimeUnits ?? false), GatedOperator.DateTimeUnits),
            (opts.NumericUnary || (config.NumericUnary ?? false), GatedOperator.NumericUnary),
            (opts.ForIncrements || (config.ForIncrements ?? false), GatedOperator.ForIncrements),
        }.Where(g => g.On).Select(g => g.Op).ToHashSet();
        bool includeGenerated = opts.IncludeGenerated || (config.IncludeGenerated ?? false);
        bool sharedOutput = opts.SharedOutput || (config.SharedOutput ?? false);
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
            Target: opts.Target,
            Tf: opts.Tf ?? config.Tf,
            Filter: opts.Filter ?? config.Filter,
            Files: opts.Files ?? config.Files,
            Since: since,
            SinceScope: sinceScope,
            // Each key on its own, CLI over config, so a repo's committed exclusion still applies under a CLI --test-class.
            Selection: TestSelection.From(
                opts.TestClass ?? config.TestClass,
                opts.ExcludeTestClass ?? config.ExcludeTestClass),
            // "auto"/unset → let the worker auto-detect the host; an explicit value is passed through.
            Host: (opts.Host ?? config.Host) is { } hv && hv != "auto" ? hv : null,
            Workers: opts.Workers ?? config.Workers ?? CpuTopology.DefaultWorkers(),
            WorkersSet: (opts.Workers ?? config.Workers) is not null,
            // A worker count someone set also caps cold runs, since it may be protecting memory. Left to
            // the default, ColdAdmission is the brake: a hung run holds a slot without using any CPU, so
            // a slot per lane made Polly's and Kevlar's later cold runs queue behind idle ones.
            ColdSlots: opts.Workers ?? config.Workers ?? Environment.ProcessorCount,
            AuditPercent: Math.Clamp(opts.Audit ?? config.Audit ?? 0, 0, 100),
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
            Json: opts.Json ?? config.Json,
            Html: opts.Html ?? config.Html,
            NoHtml: opts.NoHtml,
            ThresholdBreak: thresholdBreak,
            ThresholdBasis: thresholdBasis,
            // In the user's cache by default, shared by every worktree of the clone (HistoryStore).
            HistoryPath: opts.NoHistory ? null
                : HistoryPathFor(project, targets.Count, opts.History is { } h ? Path.GetFullPath(h) : config.History),
            Reuse: !opts.NoReuse && (config.Reuse ?? true),
            AwaitGuard: !opts.NoAwaitGuard && (config.AwaitGuard ?? true));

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

    /// <summary>
    /// Why a run can't take these several targets, before anything builds (ADR 0002); null when it can. They need one
    /// suite to build them all, through the wrapper (the two-step path stays single-target), and that suite must reach
    /// each of them: a target it doesn't reach would never be loaded, so every mutant in it would score no coverage.
    /// Two targets with the same file name would answer to one entry in the build's target list.
    /// </summary>
    internal static string? SeveralTargetsProblem(IReadOnlyList<string> targets, string? tests, string? testsProject,
        string? target)
    {
        if (testsProject is null || tests is not null || target is not null)
        {
            return "several targets are built in one pass through --tests-project; --tests and --target take one target";
        }

        var reached = ProjectDiscovery
            .ReferenceClosure([testsProject])
            .Select(PathCanon.Full)
            .ToHashSet(PathCanon.Comparer);
        if (targets.Where(t => !reached.Contains(t)).ToList() is { Count: > 0 } unreached)
        {
            return $"{Path.GetFileName(testsProject)} doesn't reference "
                + string.Join(", ", unreached.Select(Path.GetFileName))
                + ", directly or through another project: its tests can't load a target it doesn't reach";
        }

        // Two targets whose outputs share a name are refused once the build has evaluated them (BuildSinglePass): a
        // project's file name needn't be its assembly's.
        return null;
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

    /// <param name="IdBases">The id base of the instrumented target the tests load, by its assembly name (ADR 0002);
    /// null when that assembly couldn't be read.</param>
    /// <param name="Targets">Each target with its id base and how many mutants it has, in the run's order (ADR 0002):
    /// target <c>k</c>'s mutants are the <c>Count</c> ids after its <c>Base</c>.</param>
    private sealed record BuildOutput(IReadOnlyList<Mutant> Catalog, string Tests, string TargetFileName,
        InstrumentationRecovery? Recovery = null, IdBases? IdBases = null, IReadOnlyList<BuiltTarget>? Targets = null);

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

    static IdBases? BasesFor(string loadedTarget) =>
        IdBases.AssemblyNameOf(loadedTarget) is { } name ? IdBases.Single(name) : null;

    // Build + instrument. Cooperative hooks are the TEST AUTHOR's opt-in: reference
    // the optional Mutato.Testing library and flow MutationTesting.CancellationToken /
    // call MutationTesting.DeclareOperationSize (or MutationTimeGuard.Wrap for
    // TimeProviders) from your own test adapters — inert under a normal test run.
    private static BuildOutput? BuildAndInstrument(RunPlan plan) =>
        plan.TestsProject is not null && plan.Target is null
            ? BuildSinglePass(plan)
            : BuildTwoStep(plan);

    // SINGLE PASS (--tests-project, no --target override): build the TEST project
    // through csc-mutato. MSBuild flows CscToolPath down to project references, so the
    // wrapper sees the whole graph; MUTATO_ONLY makes it mutate exactly the target's
    // compilation and pass every other one through to the real csc verbatim. One
    // build, the target compiles ONCE (instrumented), and MSBuild's own copy-local
    // step lands it in the test dir — no second build, no dll swap. The target's
    // compile is forced by deleting its obj-level assembly (everything else stays
    // incremental; dependents skip when the deterministic ref assembly is unchanged).
    private static BuildOutput? BuildSinglePass(RunPlan plan)
    {
        var (bt, testsProject) = (plan.Bt, plan.TestsProject!);
        var testsTfms = bt.DetectTfms(testsProject);
        var testsTf = TfmPolicy.Pick(testsTfms, null);
        var tests = bt.GetProp(testsProject, testsTf, "TargetPath"); // resolvable pre-build
        var targets = new List<SinglePassTarget>();
        foreach (var project in plan.Projects)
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
        SetupLog.BuildStarting(
            $"  single-pass: building {Path.GetFileName(testsProject)} ({testsTf}) + instrumented "
            + string.Join(", ", targets.Select(t => $"{t.TargetFileName} ({t.Tf})"))
            + $" via {string.Join(" + ", targets.Select(t => BuildTooling.WrapperNameFor(t.Project)).Distinct())} …",
            Identity(plan, display, targets[0].Tf, Path.GetFileName(testsProject), testsTf));
        var tsw = Stopwatch.StartNew();
        foreach (var t in targets)
        {
            t.CatalogBefore = File.Exists(t.CatalogPath) ? File.GetLastWriteTimeUtc(t.CatalogPath) : default;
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
            if (t.Finish(compiles[t], testDir, plan.Tf) is not { } catalog)
            {
                return null;
            }
            catalogs.Add(catalog);
        }
        // What instrumentation kept of what it collected, over every target.
        var recovery = InstrumentationRecovery.Combine(targets.Select(t => t.Recovery).ToList());
        var upToDate = targets.All(t => t.UpToDate);
        var wrappers = string.Join(" + ", targets.Select(t => BuildTooling.WrapperNameFor(t.Project)).Distinct());
        SetupLog.Fact(SetupFact.Build, upToDate
            ? $"  build up-to-date in {tsw.Elapsed.TotalSeconds:F1}s — reused instrumented {display} + mutant catalog -> {Path.GetFileName(tests)}"
            : $"  built + instrumented in {tsw.Elapsed.TotalSeconds:F1}s -> {Path.GetFileName(tests)}",
            upToDate
                ? $"up to date · reused instrumented {RunCards.Esc(display)} and its mutant catalog [{RunCards.Faint}]· {tsw.Elapsed.TotalSeconds:F1}s[/]"
                : $"built + instrumented {RunCards.Esc(display)} via {wrappers} [{RunCards.Faint}]· {tsw.Elapsed.TotalSeconds:F1}s[/]");
        tests = Path.GetFullPath(tests);
        if (!File.Exists(tests))
        {
            SetupLog.Refuse($"tests not found: {tests}");
            return null;
        }

        if (targets.Count == 1)
        {
            return new BuildOutput(catalogs[0], tests, targets[0].TargetFileName, recovery,
                BasesFor(targets[0].LoadedIn(testDir)),
                [new BuiltTarget(targets[0].Project, targets[0].TargetFileName, 0, catalogs[0].Count)]);
        }
        return Joined(targets, catalogs, tests, testDir, recovery);
    }

    /// <summary>Several targets' catalogs as the run's one (ADR 0002): each target's ids moved up by its base, the bases
    /// packed end to end in the run's order, and the assembly names the runtime looks its base up by. Null, after saying
    /// why, when two targets' assemblies share a name or one can't be read: their ids couldn't be kept apart.</summary>
    private static BuildOutput? Joined(List<SinglePassTarget> targets, List<IReadOnlyList<Mutant>> catalogs,
        string tests, string testDir, InstrumentationRecovery? recovery)
    {
        var names = new List<string>();
        foreach (var t in targets)
        {
            if (IdBases.AssemblyNameOf(t.LoadedIn(testDir)) is not { } name)
            {
                SetupLog.Refuse(
                    $"could not read the assembly name of {t.LoadedIn(testDir)}, which its id base is keyed by");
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
            names.Select((n, k) => (n, catalogs[k].Count == 0 ? 0 : catalogs[k].Max(m => m.Id))));
        var joined = new List<Mutant>();
        var built = new List<BuiltTarget>();
        for (var k = 0; k < targets.Count; k++)
        {
            var idBase = bases.Entries[k].Base;
            joined.AddRange(idBase == 0 ? catalogs[k] : catalogs[k].Select(m => m.WithId(m.Id + idBase)));
            built.Add(new BuiltTarget(targets[k].Project, targets[k].TargetFileName, idBase, catalogs[k].Count));
        }
        return new BuildOutput(joined, tests, targets[0].TargetFileName, recovery, bases, built);
    }

    /// <summary>The targets as the run names them: the only one, or the first and how many more.</summary>
    internal static string DisplayName(IReadOnlyList<string> targetFileNames) =>
        targetFileNames.Count == 1 ? targetFileNames[0] : $"{targetFileNames[0]} + {targetFileNames.Count - 1}";

    /// <summary>One target of a single-pass build: what its instrument cache and compile need before the build, and the
    /// checks its catalog must pass after it.</summary>
    private sealed class SinglePassTarget
    {
        public required string Project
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
        public InstrumentationRecovery? Recovery
        {
            get; private set;
        }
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
            SayNewerThanHost(plan, testsTfms, targetTfms);
            var pinned = ProjectDiscovery.PinnedTargetTf(testsProject, project);
            var tf = TfmPolicy.Resolve(targetTfms, plan.Tf, tests, pinned, testsTf);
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
                Tf = tf,
                Tfms = targetTfms,
                TargetFileName = targetFileName,
                ObjDll = objDll,
                Cache = cache,
                Request = request with { CatalogPath = cache.CatalogPath },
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
            if (forced == 0 && UpToDateSkipPlausible(ObjDll, Tf))
            {
                SetupLog.Line(
                    $"  ! target obj assembly not found ({ObjDll}) — an up-to-date target may skip instrumentation");
            }
        }

        /// <summary>The target's catalog once the build is done, or null after saying why it can't be trusted.</summary>
        public IReadOnlyList<Mutant>? Finish(IReadOnlyList<TargetCompile> compiles, string testDir, string? explicitTf)
        {
            var catFile = CatalogPath;
            if (compiles.Count == 0 && !RewrittenSince(catFile, CatalogBefore)
                && ObjAssembliesOfEveryTfm(ObjDll, Tf, Tfms).Any(Cache.CompiledSinceStamp))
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
            BuildTooling.ReportSkippedGenerated(catFile, Cache.Persisted);
            Recovery = BuildTooling.ReportRecovery(catFile, Cache.Persisted);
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
                SetupLog.Refuse($"single-pass build produced no mutant catalog for {TargetFileName} — the target's "
                    + "compile was skipped as up-to-date (obj assembly not deletable?); rerun or use --tests <dll>");
                return null;
            }
            // The last word on #605, reused catalogs included: the catalog must describe the build the tests load.
            var loaded = RunHistory.TargetFrameworkOf(LoadedIn(testDir));
            if (CatalogFrameworkMismatch(TargetCompiles.CatalogFramework(catFile), loaded) is { } mismatch)
            {
                SetupLog.Refuse($"the mutant catalog describes {TargetFileName} built for {mismatch.Catalog}, but the "
                    + $"tests load it built for {mismatch.Loaded}: its verdicts would land on the wrong mutants. Rerun, "
                    + "or pass --tf for the framework the tests load");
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
        foreach (var project in ProjectDiscovery.ReferenceClosure([testsProject]).Select(PathCanon.Full))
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

    // The one red-baseline cause that is not a broken test and that the failure list cannot
    // reveal on its own: a suite only green optimised (#389 — Kevlar's GC-lifetime test,
    // Dekaf's zero-allocation ValueTask assertion; Debug extends local lifetimes and its async
    // state machines are classes). Offered only under the default, since a user who already
    // chose a configuration has already been down this road.
    internal static string? ConfigurationHint(string configuration) =>
        string.Equals(configuration, BuildTooling.DefaultConfiguration, StringComparison.OrdinalIgnoreCase)
            ? "built in Debug: if the suite's own CI tests Release (allocation, GC-lifetime or timing assertions), try --configuration Release."
            : null;

    // The TFMs the host runtime cannot load, named once for both projects. The target's list only
    // goes through TfmPolicy.Pick without an explicit --tf; the tests' always does.
    private static void SayNewerThanHost(RunPlan plan, string[] testsTfms, string[] targetTfms)
    {
        if (TfmPolicy.NewerThanHostNote(Environment.Version.Major, testsTfms, plan.Tf is null ? targetTfms : [])
            is { } note)
        {
            SetupLog.Line(note);
        }
    }

    // Legacy two-step: a prebuilt --tests dll (or an explicit --target override) —
    // plain-build the tests if a project was given, instrument the target separately,
    // then swap the instrumented assembly into the test directory.
    private static BuildOutput? BuildTwoStep(RunPlan plan)
    {
        var bt = plan.Bt;
        var tests = plan.Tests;
        var targetTfms = bt.DetectTfms(plan.Project);
        var testsTfms = plan.TestsProject is null ? [] : bt.DetectTfms(plan.TestsProject);
        SayNewerThanHost(plan, testsTfms, targetTfms);
        if (plan.TestsProject is { } testsProject)
        {
            var testsTf = TfmPolicy.Pick(testsTfms, null);
            SetupLog.BuildStarting($"  tests: building {Path.GetFileName(testsProject)} ({testsTf}) …",
                Identity(plan, Path.GetFileName(plan.Project), plan.Tf ?? "", Path.GetFileName(testsProject), testsTf));
            var tsw = Stopwatch.StartNew();
            bt.Build(testsProject, testsTf);
            tests = bt.GetProp(testsProject, testsTf, "TargetPath");
            SetupLog.Fact(SetupFact.Build, $"  tests built in {tsw.Elapsed.TotalSeconds:F1}s -> {Path.GetFileName(tests)}",
                $"tests built [{RunCards.Faint}]· {tsw.Elapsed.TotalSeconds:F1}s[/]");
        }
        tests = Path.GetFullPath(tests!);
        if (!File.Exists(tests))
        {
            Console.Error.WriteLine($"tests not found: {tests}");
            return null;
        }
        var pinned = plan.TestsProject is { } tp ? ProjectDiscovery.PinnedTargetTf(tp, plan.Project) : null;
        var tf = TfmPolicy.Resolve(targetTfms, plan.Tf, tests, pinned);
        var targetFileName = bt.GetProp(plan.Project, tf, "TargetFileName");
        if (targetFileName.Length == 0)
        {
            Console.Error.WriteLine($"could not resolve TargetFileName for {plan.Project} ({tf})");
            return null;
        }
        if (plan.TestsProject is null)
        {
            // A prebuilt --tests dll: nothing above said what this run is about to mutate.
            SetupLog.Identity(Identity(plan, targetFileName, tf, Path.GetFileName(tests),
                RunHistory.TargetFrameworkOf(tests) is { Length: > 0 } loaded ? loaded : "prebuilt"));
        }
        var target = Path.GetFullPath(plan.Target ?? Path.Combine(Path.GetDirectoryName(tests)!, targetFileName));
        if (!bt.IsInIsolatedOutput(target))
        {
            // Reachable only via an explicit --tests <dll> / --target <dll>: the user pointed us
            // at build output we did not produce, so the instrumented swap lands there. Same
            // reasoning as the --shared-output warning — after the run nothing can tell.
            SetupLog.Urgent($"  ! instrumenting in place: {target} will hold a MUTATED assembly after this run "
                            + "(--tests/--target point outside mutato's private output tree). Rebuild or clean "
                            + "that directory before packaging.");
        }
        // No framework filter here: this build compiles the target alone, for tf, so there's no second compile to
        // keep out of the catalog (#605 is the single-pass graph's problem). BuildTooling still guards against one.
        if (bt.InstrumentFromSource(plan.Project, tf, plan.Request(targetFileName), target) is not { } instrumented)
        {
            return null; // bailed to pass-through; BuildTooling already said why
        }
        return new BuildOutput(instrumented.Catalog, tests, targetFileName, instrumented.Recovery, BasesFor(target),
            [new BuiltTarget(plan.Project, targetFileName, 0, instrumented.Catalog.Count)]);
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
    private static async Task<BaselineOutcome?> RunBaselineAsync(WorkerPool pool, RunUi ui, string testDir,
        RecheckMode recheckMode, Activity? run, int attempt, Func<string?, RecheckRecord?>? remembered = null,
        (string? Project, TestSelection? Selection) suite = default)
    {
        ui.BaselineStarted();
        var firstPhase = RunTrace.Phase(run, "coverage.first", attempt: attempt);
        var covWorker = await pool.SpawnAsync(why: "coverage");
        if (covWorker is null)
        {
            firstPhase?.Stop();
            await ui.StopAsync();
            Console.Error.WriteLine(WorkerPool.StartFailure(pool.LastStartStderr, suite.Project, suite.Selection,
                Environment.CurrentDirectory));
            return null;
        }
        var covFile = Path.GetTempFileName();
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
            recheckFile = Path.GetTempFileName();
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
    private sealed record SnapshotKill(Mutant M, IReadOnlyList<(string Uid, string File)> Failures, bool SuiteFinished);

    /// <summary>What running failed tests alone showed, by mutant id. A mutant in neither set had every
    /// test pass.</summary>
    private sealed class AloneResults
    {
        public readonly ConcurrentDictionary<int, byte> Failed = new();
        public readonly ConcurrentDictionary<int, byte> NoAnswer = new();
        /// <summary>The test that failed for each of <see cref="Failed"/>, and what it said.</summary>
        public readonly ConcurrentDictionary<int, (string Uid, string? Detail)> Killers = new();
    }

    private enum SweepKind
    {
        /// <summary>The pass that scores the run.</summary>
        Scoring,
        /// <summary>The isolation audit: its own ledger, in the opposite order.</summary>
        Audit,
        /// <summary>Kills that named a snapshot file, decided again with nothing else running.</summary>
        SnapshotRecheck
    }

    private sealed class WarmSweep
    {
        // Outer read deadline = the budget the worker is already honouring + this grace.
        private const int ResGraceMs = 1500;

        private string SweepTag => sweepKind switch
        {
            SweepKind.Audit => SweepTags.Audit,
            SweepKind.SnapshotRecheck => SweepTags.Snapshot,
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
        /// <summary>The mutants a fresh read sent on to a cold full-suite run (#611): the history records them as cold,
        /// since the whole suite decided them.</summary>
        public readonly ConcurrentDictionary<int, byte> KillRecheckCold = new();

        /// <summary>MUTATO_KILL_RECHECK_CONTROL=fail takes every fresh read's kill as unvouched for, so it goes on to a
        /// cold run: for fixtures, whose tests can't fail alone on cue; never a real run's setting.</summary>
        private static readonly bool KillRecheckControlFails =
            Environment.GetEnvironmentVariable("MUTATO_KILL_RECHECK_CONTROL") == "fail";
        // Clean replay (#568): a warm kill's failing test runs again in the same worker with no mutant active. On a
        // first reading, a failure there means the worker fails it whatever the mutant does (an earlier mutant built a
        // cached object, a leaked thread wrote to the console), so the worker is replaced and the mutant re-decided in a
        // fresh one. On a kill already decided in a fresh worker, it means the mutant left the worker failing its own
        // killer: the verdict stands and the worker is replaced before the next mutant inherits it.
        // MUTATO_CLEAN_REPLAY=0 turns it off.
        public static readonly bool CleanReplayOn = Environment.GetEnvironmentVariable("MUTATO_CLEAN_REPLAY") != "0";
        public int CleanReplays, CleanReplayFails, CleanReplayOverturned, CleanReplayRecycles, CleanReplaysTrusted, CleanReplayUnreplayable;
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

        // Sweep-mechanics counters, frozen into a SweepStats by Stats() once RunAsync completes.
        public long WarmMs;
        public int TimeoutKilled, CrashKilled, Respawns;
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
        private int recycleWarned, requeueWarned, carriedWarned;
        // Requeue-ONCE bookkeeping, sweep-wide rather than per worker: a mutant that coop-times
        // out gets exactly one confirmation rerun, wherever it lands next.
        private readonly ConcurrentDictionary<int, byte> requeuedOnce = new();
        /// <summary>Kills whose failure named a snapshot file: provisional until decided alone.</summary>
        public readonly ConcurrentBag<SnapshotKill> SnapshotKills = new();
        public readonly ConcurrentBag<(Mutant m, int ceiling)> HardKills = new();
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
            IReadOnlySet<int>? killedLastRun = null)
        {
            this.killedLastRun = killedLastRun ?? new HashSet<int>();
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
            // LPT order: longest-budget (hang-prone, slow-suite) mutants first, so their waits
            // overlap the fast body across the pool instead of trailing into an idle drain.
            // The audit pass (#170) inverts it — SPT — for one reason: it must not reproduce the
            // first pass's lane composition, or it would re-derive the same contaminated verdicts
            // and report a clean bill of health. Inverting guarantees a different mutant reaches
            // each type first in each lane, which is exactly the variable under test. It costs
            // the LPT drain-tail optimisation, which the audit (a fraction of the catalog, run
            // while the cold phase is still going) can afford.
            queue = new ConcurrentQueue<Mutant>(kind == SweepKind.Audit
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

                        var r = await RunOneTestAsync(worker, m, uid, lane + 1);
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
                var (started, r) = await RunFreshAsync(m.Id, rest, "cold-probe-set", span, cold, boundedStart: true);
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

            var (started, r) = await RunFreshAsync(m.Id, uids, why, span, cold, boundedStart: true);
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
                boundedStart: true);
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
            string[] uids = [uid];
            var tmo = budget.AdaptiveMs(uids);
            var inact = budget.InactivityMs(uids);
            for (var i = 0; i < 2; i++)
            {
                var runSpan = RunTrace.WarmRun(span, 0, 0, worker);
                runSpan?.SetTag("alone", "clean-replay-vet");
                RunResult? result = null;
                try
                {
                    await worker.SendAsync(RunCommand.Format(0, tmo, inact, budget.EnvelopeCeiling(uids),
                        budget.PerTestBudgets(uids, tmo), baseline.Skipped));
                    var line = worker.Prg
                        ? await worker.ReadResRollingAsync("RES 0 ", tmo + ResGraceMs, inact + ResGraceMs)
                        : await worker.ReadUntilAsync("RES 0 ", tmo + ResGraceMs);
                    result = RunResult.Parse(line);
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException)
                {
                    result = null;
                }
                finally
                {
                    RunTrace.EndWarmRun(runSpan, result);
                }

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
        /// <param name="boundedStart">The worker gets <see cref="ColdProbePlan.ReadyTimeoutMs"/> to start, not the cold
        /// run's hard kill: for a try whose cold run follows if it doesn't start.</param>
        private async Task<(bool Started, RunResult? Result)> RunFreshAsync(int mutantId, string[] uids, string why,
            Activity? span, ColdBudget? cold = null, bool boundedStart = false)
        {
            var worker = cold is { } c
                ? await pool.SpawnAsync(mutantId == 0 ? null : mutantId, why,
                    readyTimeoutMs: boundedStart
                        ? ColdProbePlan.ReadyTimeoutMs(pool.FirstReadyMs, c.HardKillMs)
                        : c.HardKillMs,
                    deadlineMs: c.DeadlineMs)
                : await pool.SpawnAsync(mutantId == 0 ? null : mutantId, why);
            if (worker is null)
            {
                return (false, null);
            }

            var tmo = budget.AdaptiveMs(uids);
            var inact = budget.InactivityMs(uids);
            var runSpan = RunTrace.WarmRun(span, mutantId, 0, worker);
            runSpan?.SetTag("alone", why);
            RunResult? result = null;
            try
            {
                await worker.SendAsync(RunCommand.Format(mutantId, tmo, inact, budget.EnvelopeCeiling(uids),
                    budget.PerTestBudgets(uids, tmo), baseline.Skipped));
                var line = worker.Prg
                    ? await worker.ReadResRollingAsync($"RES {mutantId} ", tmo + ResGraceMs, inact + ResGraceMs)
                    : await worker.ReadUntilAsync($"RES {mutantId} ", tmo + ResGraceMs);
                result = RunResult.Parse(line);
                return (true, result);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                return (true, null);
            }
            finally
            {
                RunTrace.EndWarmRun(runSpan, result);
                worker.Kill(why);
            }
        }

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
        /// bound: this re-checks a survivor after its cold run, so nothing follows if it gives up.</summary>
        public async Task<(string Uid, string? Detail)?> FailsFreshAsync(Mutant m, string[] uids, ColdBudget cold)
        {
            var (_, r) = await RunFreshAsync(m.Id, uids, "snapshot-survivor", TracePhase, cold);
            return r is { Failed: > 0, Cancelled: false, CarriedFrom: 0, GuardKill: false } k
                && k.Detail?.Contains(nameof(MutationTimeoutException), StringComparison.Ordinal) != true
                ? (k.KilledBy ?? uids[0], k.Detail)
                : null;
        }

        private async Task<RunResult?> RunOneTestAsync(Worker worker, Mutant m, string uid, int lane)
        {
            string[] only = [uid];
            var tmo = budget.AdaptiveMs(only);
            var inact = budget.InactivityMs(only);
            var span = RunTrace.WarmRun(TracePhase, m.Id, lane, worker);
            span?.SetTag("alone", uid);
            RunResult? result = null;
            try
            {
                await worker.SendAsync(RunCommand.Format(m.Id, tmo, inact, budget.EnvelopeCeiling(only),
                    budget.PerTestBudgets(only, tmo), baseline.Skipped));
                var line = worker.Prg
                    ? await worker.ReadResRollingAsync($"RES {m.Id} ", tmo + ResGraceMs, inact + ResGraceMs)
                    : await worker.ReadUntilAsync($"RES {m.Id} ", tmo + ResGraceMs);
                result = RunResult.Parse(line);
                return result;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                return null;
            }
            finally
            {
                RunTrace.EndWarmRun(span, result);
            }
        }

        /// <summary>The counters above as an immutable record — what the report reads, so it
        /// never holds the live scheduler.</summary>
        public SweepStats Stats() => new(WarmMs, TimeoutKilled, CrashKilled, Respawns, Requeued,
            UnderRanKilled, HardKills.ToList(), new Dictionary<int, int>(BudgetOf),
            new WarmRecycles(DriftRecycles, BurstRecycles, TimeoutRequeues), ColdConfirmations, WarmFirstRechecks,
            OffFlowRechecks, LanesMax);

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

            await Task.WhenAll(lanes);
            if (auditPass)
            {
                return;
            }

            if (CarriedRedecided > 0)
            {
                ui.Note(
                    $"  note      : {CarriedRedecided} kill(s) failed on an exception carried over from an earlier mutant in the same worker (a cached Lazy<T>, a faulted Task) and were re-decided in a fresh worker; {CarriedOverturned} of them survived there.");
            }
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

        /// <param name="before">What the same worker held before the mutant; null when the mutant ended in another.
        /// </param>
        /// <returns>What the worker holds now; null once it has exited.</returns>
        private long? MeasureLane(Worker worker, int lane, long? before = null, Mutant? m = null)
        {
            if (worker.Usage() is not { } usage)
            {
                return null;
            }

            if (!auditPass && before is { } held && m is not null)
            {
                Memory.Observe(held, usage.Bytes, usage.PeakBytes, classesOf(m));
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

        private static void Retire(Worker worker, string why, LaneGap gap)
        {
            gap.Open();
            worker.Kill(why);
        }

        /// <summary>The replacement for a retired worker; the gap closes whether or not it started, since a lane
        /// without one ends.</summary>
        private async Task<Worker?> ReplaceAsync(string why, LaneGap gap)
        {
            try
            {
                return await pool.SpawnAsync(why: why);
            }
            finally
            {
                gap.Close();
            }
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

            var worker = await pool.SpawnAsync(why: sweepKind == SweepKind.Scoring ? "lane" : SweepTag);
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

            while (!abort.IsCancellationRequested && lane <= allowedLanes && queue.TryDequeue(out var m))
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

                async Task<RunResult?> RunOnce()
                {
                    var runSpan = RunTrace.WarmRun(mutantSpan, m.Id, lane, worker);
                    RunResult? result = null;
                    try
                    {
                        await worker.SendAsync(RunCommand.Format(m.Id, tmo, inact, envelope, tests, baseline.Skipped));
                        var line = worker.Prg
                            ? await worker.ReadResRollingAsync($"RES {m.Id} ", tmo + ResGraceMs, inact + ResGraceMs)
                            : await worker.ReadUntilAsync($"RES {m.Id} ", tmo + ResGraceMs); // outer = budget + grace
                        result = RunResult.Parse(line);
                        return result;
                    }
                    catch (Exception e) when (e is IOException or ObjectDisposedException)
                    {
                        // The worker died mid-flight (broken pipe on the RUN send, or its stdout closed) —
                        // a mutant that crashed the host, or a host killed out from under us. Treat exactly
                        // like a non-response: the null path below hard-kills + respawns instead of letting
                        // an unhandled broken-pipe abort the whole sweep.
                        return null;
                    }
                    finally
                    {
                        RunTrace.EndWarmRun(runSpan, result);
                        if (!auditPass && result is { Failed: > 0, Cancelled: false, CarriedFrom: 0, KilledBy: { } by })
                        {
                            TallyKiller(m, by);
                        }
                    }
                }
                // The drift watch measures the DECIDING run, not the pair below: a re-check for
                // the passed-count gate doubles the wall without the worker having slowed at all.
                long lastRunAt = Stopwatch.GetTimestamp();

                // Passed-count gate (#110 / G-100): before trusting a would-be Survivor, the
                // covering tests must actually have run. A completed zero-failure run that
                // matched fewer tests than covered the mutant is re-run ONCE for a definitive
                // count — a transient drop then heals, while a persistent shortfall (real
                // test-id drift) is scored below, never a clean survivor.
                async Task<RunResult?> RunGated()
                {
                    var once = await RunOnce();
                    if (once is { } first && first.UnderRan(tests.Length))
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

                    return once;
                }

                // Retire this worker and carry on in a fresh one, where no earlier mutant has run.
                // False when there is no fresh one to carry on in, and the mutant stays unscored.
                async Task<bool> MoveToFreshWorkerAsync(string why)
                {
                    Retire(worker, why, gap);
                    worker = abort.IsCancellationRequested ? null : await ReplaceAsync(why, gap);
                    if (worker is null)
                    {
                        ledger.Record(m.Id, MutantStatus.Pending, t.ElapsedMilliseconds);
                        mutantSpan?.Stop();
                        return false;
                    }

                    Interlocked.Increment(ref Respawns);
                    drift = new DriftDetector();
                    lastRunAt = Stopwatch.GetTimestamp();
                    return true;
                }

                var sizedWorker = worker;
                var sizeBefore = worker.Usage()?.Bytes;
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
                bool warmFirstRecheck = carriedFrom == 0 && confirmCold.Contains(m.Id) && !seenBefore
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
                if (killRecheck)
                {
                    Interlocked.Increment(ref KillRechecks);
                    if (!await MoveToFreshWorkerAsync("kill-recheck"))
                    {
                        return;
                    }

                    res = await RunGated();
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
                bool cleanReplayed = false, replaySkippedTrusted = false, replayPassed = false;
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
                                Interlocked.Increment(ref CleanReplayOverturned);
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
                if (killRecheck && coldQueue is not null && !abort.IsCancellationRequested
                    && freshEnd == FreshReadEnd.NamedKill && res is { KilledBy: { } recheckKiller }
                    && (!replayPassed || KillRecheckControlFails))
                {
                    if (!replayable.TryGetValue(recheckKiller, out var passesAlone))
                    {
                        if (!await MoveToFreshWorkerAsync("kill-recheck-control"))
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
                if (killRecheck && !killRecheckToCold && res is { } freshRead && (freshRead.Failed > 0 || freshRead.Cancelled))
                {
                    Interlocked.Increment(ref KillRechecksOverturned);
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

                    RunResult? clean = null;
                    var replaySpan = RunTrace.WarmRun(mutantSpan, 0, 0, worker);
                    replaySpan?.SetTag("alone", "clean-replay");
                    try
                    {
                        await worker.SendAsync(RunCommand.Format(0, tmo, inact, envelope, one, baseline.Skipped));
                        var line = worker.Prg
                            ? await worker.ReadResRollingAsync("RES 0 ", tmo + ResGraceMs, inact + ResGraceMs)
                            : await worker.ReadUntilAsync("RES 0 ", tmo + ResGraceMs);
                        clean = RunResult.Parse(line);
                    }
                    catch (Exception e) when (e is IOException or ObjectDisposedException)
                    {
                        clean = null;
                    }
                    finally
                    {
                        RunTrace.EndWarmRun(replaySpan, clean);
                        Interlocked.Add(
                            ref CleanReplayMs,
                            (long)Stopwatch.GetElapsedTime(replayStart).TotalMilliseconds);
                        // The drift watch times the deciding run alone: a replay after it isn't the worker slowing.
                        lastRunAt += Stopwatch.GetTimestamp() - replayStart;
                    }

                    return clean is { Failed: 0, Cancelled: false } replayed
                        && !replayed.UnderRan(1);
                }

                t.Stop();
                long lastRunMs = (long)Stopwatch.GetElapsedTime(lastRunAt).TotalMilliseconds;
                // Which path decided this verdict, for the report's statusReason (#467): a mutant
                // re-scored after a withdrawn timeout must say so, or a squeeze reads as a plain run.
                var path = cleanReplayed
                    ? "fresh worker, re-decided after its failing test failed again with no mutant active"
                    : carriedFrom > 0
                        ? $"fresh worker, re-decided after a failure carried over from an earlier run of mutant #{carriedFrom}"
                        : warmFirstRecheck
                            ? "fresh worker, a warm-first kill read a second time"
                            : offFlowRecheck
                                ? "fresh worker, a kill hit off its test's flow read a second time"
                                : survivorRecheck
                                    ? "fresh worker, a kill of last run's survivor read a second time"
                                    : killRecheck
                                        ? "fresh worker, a survivor of last run's kill read a second time"
                                        : seenBefore || replaySkippedTrusted
                                            ? "warm lane, the kill the run history saw last run, by the same test"
                                            : requeuedOnce.ContainsKey(m.Id)
                                                ? "warm lane, re-scored after a cooperative timeout"
                                                : sweepKind == SweepKind.SnapshotRecheck
                                                    ? "warm lane, re-decided alone after failing on a snapshot file"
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
                        ledger.Record(m.Id, MutantStatus.Pending, t.ElapsedMilliseconds);
                        TraceVerdict(MutantStatus.Pending, "kill-recheck-unvouched", 0, 0);
                        Interlocked.Increment(ref KillRechecksToCold);
                        KillRecheckCold.TryAdd(m.Id, 0);
                        if (!auditPass)
                        {
                            ui.ColdQueued(m);
                            ui.WarmFinished(lane, m, MutantStatus.Pending, coopTimeout: false, hardKill: true);
                        }

                        coldQueue!.TryWrite(m);
                    }
                    else
                    {
                        // truly stuck past cancellation -> killed; hard-kill + respawn.
                        var exitCode = worker.ExitCodeWithin(CrashExitWaitMs);
                        var overrun = HardKillOverrun(exitCode, worker.Prg, lastRunMs, tmo, inact, expectedMs,
                            budget.TrySlowestMs(covTests[m.Id], out var slowestMs) ? slowestMs : null,
                            OverstayOverrun());
                        ledger.Record(m.Id, MutantStatus.Killed, t.ElapsedMilliseconds, "hard-killed past its budget",
                            // No RES at all: the worker crashed, closed its pipe, went silent past the
                            // inactivity window, or overran the total budget. Which one is not knowable
                            // here, so the reason names the limits without claiming one expired.
                            reason: $"{path}: hard-killed — the worker returned no verdict (crashed, went silent, "
                                + $"or overran its {tmo} ms budget + {ResGraceMs} ms grace)",
                            overrun: overrun);
                        Interlocked.Increment(ref CrashKilled);
                        TraceVerdict(MutantStatus.Killed, "hard-kill", 0, 0);
                        HardKills.Add((m, envelope));
                        if (!auditPass)
                        {
                            ui.WarmFinished(lane, m, MutantStatus.Killed, coopTimeout: false, hardKill: true);
                        }
                    }
                    Retire(worker, "hard-kill", gap);
                    // Replaced only while there is work left for the replacement. The sweep waits on every lane, so
                    // a worker started after the last mutant held its end for a whole worker start, the other lanes idle.
                    if (queue.IsEmpty)
                    {
                        return;
                    }

                    if (!auditPass)
                    {
                        ui.Respawn(lane);
                    }
                    worker = await ReplaceAsync("hard-kill", gap);
                    if (worker is null)
                    {
                        return;
                    }

                    Interlocked.Increment(ref Respawns);
                    drift = new DriftDetector();
                    continue;
                }
                Interlocked.Add(ref WarmMs, t.ElapsedMilliseconds);
                if (r.Cancelled && !killRecheckToCold) // cooperative timeout (worker still alive); a fresh read's goes cold
                {
                    Interlocked.Increment(ref TimeoutKilled);
                }

                MutantStatus status;
                if (confirmCold.Contains(m.Id) && !r.Cancelled && r.Failed == 0)
                {
                    // Not a survivor yet: the context outside any test hasn't been replayed. Nor
                    // does an under-run earn the conservative kill below, when a run that can
                    // observe the answer is on offer. Pending until the cold run decides, so a
                    // Ctrl-C leaves it unscored. Recorded BEFORE the enqueue, so the only writer
                    // that can follow it is that cold run.
                    status = MutantStatus.Pending;
                    ledger.Record(m.Id, status, t.ElapsedMilliseconds);
                    TraceVerdict(status, "warm-first", r.Passed, r.Failed);
                    Interlocked.Increment(ref ColdConfirmations);
                    if (!auditPass)
                    {
                        ui.ColdQueued(m);
                    }

                    coldQueue!.TryWrite(m);
                }
                else if (killRecheckToCold)
                {
                    // Killed in the fresh read with nothing to vouch for the kill (its test fails alone with no mutant
                    // active, or no test is named, or it timed out or under-ran): no evidence either way, so the cold
                    // full-suite run decides, as it does a warm-first survivor's.
                    status = MutantStatus.Pending;
                    ledger.Record(m.Id, status, t.ElapsedMilliseconds);
                    TraceVerdict(status, "kill-recheck-control", r.Passed, r.Failed);
                    Interlocked.Increment(ref KillRechecksToCold);
                    KillRecheckCold.TryAdd(m.Id, 0);
                    if (!auditPass)
                    {
                        ui.ColdQueued(m);
                    }

                    coldQueue!.TryWrite(m);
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
                    ledger.Record(m.Id, status, t.ElapsedMilliseconds, "covering tests under-ran",
                        reason: $"{path}: covering tests under-ran — {r.Ran} of {tests.Length} ran, twice");
                    TraceVerdict(status, "under-ran", r.Passed, r.Failed);
                }
                else
                {
                    status = (r.Failed > 0 || r.Cancelled) ? MutantStatus.Killed : MutantStatus.Survived;
                    ledger.Record(m.Id, status, t.ElapsedMilliseconds, r.Cancelled ? "cooperative timeout" : null,
                        killedBy: r.Cancelled ? null : r.KilledBy, reason: VerdictReason.Warm(path, r, tmo),
                        overrun: r.Cancelled ? TimeoutOverrun(lastRunMs, tmo, expectedMs, OverstayOverrun()) : 0);
                    TraceVerdict(status, r.Cancelled ? "coop-timeout" : "res", r.Passed, r.Failed,
                        requeued: mutantSpan is not null && r.Cancelled && !requeuedOnce.ContainsKey(m.Id));
                    if (sweepKind == SweepKind.Scoring && status == MutantStatus.Killed && r.SnapshotFile is { } file)
                    {
                        SnapshotKills.Add(
                            new SnapshotKill(m, r.KilledBy is { } uid ? [(uid, file)] : [], SuiteFinished: false));
                    }
                }
                if (!auditPass)
                {
                    ui.WarmFinished(lane, m, status, r.Cancelled && !killRecheckToCold, hardKill: false);
                }

                var held = MeasureLane(worker, lane, ReferenceEquals(worker, sizedWorker) ? sizeBefore : null, m);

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
                    // as well would race it for the verdict.
                    if (RunHistory.RequeuesTimeout(r.Cancelled, killRecheckToCold, requeuedOnce.ContainsKey(m.Id))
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
                                    $"  ! lane {lane}: mutant #{m.Id} timed out and is re-scored once later in the sweep — a budget spent under contention looks exactly like a hang, and only the second reading tells them apart (#320). No budget was moved.");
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
                    budget.TryPredictedMs(covTests[m.Id], out var predicted) ? predicted : null))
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
                            + $"mutant, over a lane's share of the memory ({MemoryPlan.Gb(LaneCeilingBytes)}) (#609). "
                            + "Between mutants, so scored verdicts stand.");
                    }
                }

                if (recycle != DriftVerdict.None || poisonedBy is not null || overMemory)
                {
                    // Loud on first fire only — one line per run, not per recycle. The trust
                    // note and the counters carry the totals.
                    if (recycle != DriftVerdict.None && !auditPass && Interlocked.Exchange(ref recycleWarned, 1) == 0)
                    {
                        ui.Note(recycle == DriftVerdict.SustainedDrift
                            ? $"  ! lane {lane}: worker recycled — its reruns had drifted, getting steadily slower against what the coverage pass predicted (#293). No budget was stretched; scored verdicts stand."
                            : $"  ! lane {lane}: worker recycled — {DriftDetector.BurstK} consecutive mutants timed out in it, which is the worker's problem and not theirs (#293). Each is re-scored once, outside that process.");
                    }

                    var why = recycle switch
                    {
                        DriftVerdict.SustainedDrift => "recycle-drift",
                        DriftVerdict.TimeoutBurst => "recycle-burst",
                        _ when overMemory => "recycle-memory",
                        _ => "clean-replay-poisoned",
                    };
                    Retire(worker, why, gap);
                    // Ctrl-C: don't spend a spawn on a lane that is about to drain; nor on one with nothing left to run.
                    if (abort.IsCancellationRequested || queue.IsEmpty)
                    {
                        return;
                    }

                    if (!auditPass)
                    {
                        ui.Respawn(lane);
                    }

                    worker = await ReplaceAsync(why, gap);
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

                        Retire(worker, "clean-replay-vet", gap);
                        worker = abort.IsCancellationRequested || queue.IsEmpty
                            ? null
                            : await ReplaceAsync("clean-replay-vet", gap);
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
                // that, Kevlar's probes ran one at a time at 24 lanes and outlasted the warm phase by 58 s. A mutant
                // that gets no try doesn't wait for a probe slot at all.
                var started = false;
                if (freshKill is not null && !abort.IsCancellationRequested)
                {
                    FreshKill? known = null;
                    try
                    {
                        if (freshKill(m, coldSpan) is { } attempt)
                        {
                            await probeGate.WaitAsync(abort);
                            try
                            {
                                if (!quiet)
                                {
                                    ui.ColdStarted(m);
                                }
                                started = true;
                                known = await attempt();
                            }
                            finally
                            {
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
                    ProcessStartInfo psi;
                    if (TestHostRegistry.Info(effHost).ColdViaWorker)
                    {
                        // Run the suite through a fresh mutato cold worker (the test selection rides along
                        // inside the recipe) rather than `dotnet exec tests.dll`. Required for VSTest,
                        // whose test app has an EMPTY auto-generated Main — a bare exec would run
                        // nothing, exit 0, and score every cold mutant Survived. Preferred everywhere
                        // else because a bare exec keeps mutato out of the loop: it cannot stop at the
                        // first failure, and it cannot tell a hung suite from a slow one.
                        psi = pool.ColdRunPsi();
                    }
                    else
                    {
                        psi = new ProcessStartInfo("dotnet")
                        {
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false
                        };
                        psi.ArgumentList.Add("exec");
                        psi.ArgumentList.Add(tests);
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
                    // Only a bailing worker acts on this (a bare exec has nothing watching, and VSTest's
                    // cold runner ignores it), and only when the baseline had timings to size the window
                    // from.
                    if (budget.StallMs > 0 && TestHostRegistry.Info(effHost).ColdWorkerBails)
                    {
                        psi.Environment["MUTANT_STALL_MS"] = budget.StallMs.ToString();
                    }

                    var viaWorker = TestHostRegistry.Info(effHost).ColdViaWorker;
                    var attempt = RunTrace.ColdAttempt(
                        coldSpan,
                        m.Id,
                        // A bailing cold worker always stops at the first failure; a bare exec only
                        // when it was handed the fail-fast arguments.
                        viaWorker ? TestHostRegistry.Info(effHost).ColdWorkerBails : withBail && execBail.Length > 0,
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
        WarmRecycles Recycles, int ColdConfirmations, int WarmFirstRechecks, int OffFlowRechecks, int LanesMax);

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
        // Mutants hit off their test's flow and attributed to the running test, decided warm.
        IReadOnlyList<Mutant>? OffFlow = null,
        // Verdicts taken from the run history without re-running them (#502).
        ReuseSummary? Reuse = null,
        // The target files the tests compile their own copy of, as one sentence (#572).
        string? Linked = null,
        // The coverage pass's seconds when the default recheck skipped itself for them, else 0 (#614).
        double RecheckSkippedS = 0,
        // Which target a mutant belongs to, in a run with several (ADR 0002); null for a run's only target.
        Func<Mutant, string>? TargetOf = null);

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
                $"  ! run aborted (Ctrl-C) — partial results below; {outcome.Pending} of {outcome.Scored} mutants were never scored");
        }
        // The HTML report is the default artifact (.mutato/reports/mutation-report.html
        // unless --html points elsewhere; --no-html opts out). With it on, per-mutant
        // detail (survivor diffs, the hard-kill tail) moves off stdout — the report is
        // where mutants are read; --no-html keeps the full dumps (CI logs with no
        // artifact store). Nothing is created on disk until the report is written below.
        var htmlPath = plan.NoHtml
            ? null
            : plan.Html ?? MutatoDir.DefaultHtmlReportPath(Directory.GetCurrentDirectory());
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
            SuiteIdempotent: ctx.FirstTouch.Ran && !ctx.FirstTouch.Unsupported ? ctx.FirstTouch.Idempotent : null,
            FirstTouchFound: ctx.FirstTouch.Found, FirstTouchRerouted: ctx.FirstTouch.Rerouted,
            CandidatesCollected: ctx.Recovery?.Collected ?? 0, CandidatesKept: ctx.Recovery?.Kept ?? 0,
            CandidateFilesReverted: ctx.Recovery?.RevertedFiles ?? 0,
            HtmlPath: htmlPath is { } h
                ? Path.GetRelativePath(Directory.GetCurrentDirectory(), h) is { } rel && !rel.StartsWith(
                    "..",
                    StringComparison.Ordinal) ? rel : h
                : null,
            Aborted: ctx.Aborted,
            Basis: plan.ThresholdBasis,
            Untested: outcome.UntestedByFile(),
            FluentGrouped: MutantIdioms.FluentGroups(outcome.Survivors).Sum(g => g.Count()),
            RecheckSkippedS: ctx.RecheckSkippedS));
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
                ui.Report(
                    $"      #{d.Mutant.Id,-5} {d.Mutant.Location,-32} {d.First} → {d.Second}   ({d.Mutant.Operator})");
            }
            if (bad.Divergences.Count > 20)
            {
                ui.Report($"      … and {bad.Divergences.Count - 20} more");
            }
            ui.Report(
                "    Reported verdicts are the first pass's, unchanged — the audit observes, it does not re-score.");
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
                + "any that timed out again kept its Killed on that second, independent reading. No budget was moved.");
        }
        // #334: the totals behind the one live note above. The band this covers is the QUIET one —
        // a run can pile up ten thousand failed binds without the drift watch's 500 ms tolerance
        // ever clearing, which is precisely the case CI has a guard for and a user's run did not.
        if (ctx.Binds is { Workers: > 0 } binds)
        {
            ui.Report($"  note      : {binds.Workers} warm worker(s) repeatedly failed to bind an assembly "
                + $"(worst: {binds.WorstName}, at least {binds.WorstCount:N0} times). Nothing caches a failed bind, so this "
                + "costs wall time and, at scale, fabricated timeout kills (#298). Usually a version skew — no "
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
            ui.Report($"  note      : {warmFirst.Count} mutant(s) also hit outside any test ran warm first: "
                + $"{warmFirst.Count - ctx.Sweep.ColdConfirmations} killed there and again in a fresh worker, "
                + $"{ctx.Sweep.ColdConfirmations} went on to a cold full-suite run, the only thing that replays what ran "
                + $"outside a test ({ctx.Sweep.WarmFirstRechecks} kill(s) read twice).");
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
        if (Environment.GetEnvironmentVariable("MUTATE_TIMING") is { Length: > 0 } timingFile)
        {
            var hardIds = sweep.HardKills.Select(h => h.M.Id).ToHashSet();
            File.WriteAllLines(timingFile, ctx.WarmCovered
                .OrderByDescending(m => outcome.Of(m).Millis)
                .Select(
                    m => $"{m.Id}\t{m.Location}\t{m.Operator}\t{ctx.CovMap.GetValueOrDefault(m.Id)?.Length ?? 0}\t{sweep.BudgetOf.GetValueOrDefault(m.Id)}\t{outcome.Of(m).Millis}\t{outcome.StatusOf(m)}\t{(hardIds.Contains(m.Id) ? "HARD" : "")}")
                .Prepend("id\tlocation\toperator\tcovering\tbudgetMs\telapsedMs\tstatus\thardKill"));
            ui.Report($"  timing TSV: {timingFile}");
        }

        var survivors = outcome.Survivors.ToList();
        if (survivors.Count > 0 && htmlPath is null)
        {
            // No HTML artifact: the per-survivor source-diff dump stays on stdout (CI logs
            // with no artifact store). With HTML on, the summary's report row is the pointer.
            ui.Report($"\n  {survivors.Count} surviving mutants (test gaps):");
            ui.Report(MutantPresenter.RenderReport(survivors, outcome));
        }
        if (plan.Json is { } jf)
        {
            WriteArtifact(jf, ReportSchema.BuildReport(
                outcome, plan.Config.Thresholds?.High, plan.ThresholdBreak, ctx.CovMap));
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
            WriteArtifact(hf, HtmlReport.Render(outcome, ctx.TargetFileName, ctx.CovMap,
                TrustNotes.For(ctx.Audit, ctx.FirstTouch, ctx.Recovery,
                    ctx.Sweep.Recycles.Plus(ctx.AuditRecycles), ctx.Binds, ctx.Reuse, outcome.FirstTouchLeftWarm,
                    ctx.Linked),
                plan.ThresholdBasis,
                ctx.TargetOf));
        }
        return ExitCodes.ForReport(outcome, ctx.Aborted, plan.ThresholdBreak, plan.ThresholdBasis);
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
    private static int SinceNothingToMutate(RunPlan plan, string why)
    {
        var baseSha = plan.SinceScope!.BaseSha;
        Console.WriteLine(
            $"  --since {plan.Since}: {why} since merge-base {baseSha[..Math.Min(12, baseSha.Length)]} — nothing to mutate.");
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
