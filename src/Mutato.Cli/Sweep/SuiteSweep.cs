using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Mutato.Cli.Coverage;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Setup;
using Mutato.Cli.Tracing;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Sweep;

/// <summary>
/// One suite's sweep (ADR 0002): reuse from the history, then the warm sweep, the cold phase beside it, the isolation
/// audit and the rechecks, all into the suite's ledger. It takes the suite as its coverage pass routed it, and what its
/// history says of each mutant; what it leaves here is what the report and the history read.
/// </summary>
internal sealed class SuiteSweep(Suite suite, SuiteHistory suiteHistory, SuiteCoverage covered)
{
    public ReuseOutcome? Reuse
    {
        get; private set;
    }
    /// <summary>The warm sweep, with what its lanes counted.</summary>
    public WarmSweep Warm
    {
        get; private set;
    } = null!;
    public ColdPhaseOutcome ColdOutcome
    {
        get; private set;
    } = null!;
    public IsolationAudit? Audit
    {
        get; private set;
    }
    public WarmRecycles AuditRecycles
    {
        get; private set;
    }
    /// <summary>The run's clock when the sweep started, when its warm lanes and when its audit finished, and the
    /// sweep's own wall time.</summary>
    public TimeSpan SweepStart
    {
        get; private set;
    }
    public TimeSpan TWarm
    {
        get; private set;
    }
    public TimeSpan TAudit
    {
        get; private set;
    }
    /// <summary>Wall time spent in serial post-cold rechecks (alone, shared-failure, unstable, snapshot).</summary>
    public TimeSpan TRecheck
    {
        get; private set;
    }
    public TimeSpan SweepWall
    {
        get; private set;
    }
    /// <summary>The run's clock when the sweep finished, before the UI closes it; null until then.</summary>
    public TimeSpan? SweepEnd
    {
        get; private set;
    }

    /// <summary>Reuse from the history, then the warm sweep, the cold phase beside it, the isolation audit and the
    /// snapshot recheck, all into the suite's ledger. <paramref name="runBegan"/> is the run clock's start, a
    /// timestamp on the plan's <see cref="RunPlan.Time"/>.</summary>
    /// <param name="survivorDecision">How the run decides a mutant, for a survivor's entry to be checked against:
    /// every suite's decision that would run it, as one (<see cref="RunHistory.Decided"/>). A kill's is its own
    /// suite's alone.</param>
    public async Task RunAsync(RunUi ui, Activity? run, AbortSignal abort, long runBegan,
        Func<Mutant, SuiteDecision> survivorDecision)
    {
        SweepStart = suite.Plan.Time.GetElapsedTime(runBegan);
        var (plan, coverage, history, ledger) =
            (suite.Plan, covered.Data, suiteHistory.Loaded, suite.Ledger);
        var (warmCovered, cold, warmFirst, offFlow) = (covered.WarmCovered, covered.Cold, covered.WarmFirst, covered.OffFlow);
        var (coldBudget, memory) = (covered.ColdBudget, covered.Memory);
        var (pool, effHost, tests, testDir, historyHost) = (suite.Pool, suite.EffHost, suite.Tests, suite.TestDir,
            suiteHistory.Host);

        // If an overlapped recheck already finished, or memory is already tight at 1 lane, fold it in before starting
        // any sweep workers so memory stays inside its budget.
        if (covered.PendingRecheck is { } earlyPending && (earlyPending.IsCompleted || (memory.Heavy && plan.Workers == 1)))
        {
            covered.ApplyRecheck(await earlyPending.Completion, ui, abort.Token.IsCancellationRequested);
        }
        var baseline = covered.Baseline;
        var firstTouch = covered.FirstTouch;
        var typeInitFirst = covered.TypeInitFirst;
        var pendingRecheck = covered.PendingRecheck;

        // Every warm mutant in a source file, reused or not, lends its covering tests to that file's first-touch
        // reads. Also kept by id so an overlapped recheck can reconcile any reused mutant it identifies as first-touch.
        var fileSiblings = warmCovered.ToList();
        var warmById = warmCovered.ToDictionary(m => m.Id);
        var reuse = history is not null && plan.Reuse == ReuseMode.Verdicts
            ? HistoryReuse.Reuse(history, warmCovered, cold,
                (m, e) => e.Verdict == HistoryVerdict.Survived ? survivorDecision(m) : suiteHistory.DecisionOf(m),
                suiteHistory.LeftToRun, plan.TimeoutSec, ledger, ui, RunHistory.Today(plan.Time))
            : null;
        Reuse = reuse;
        if (reuse is { Reused.Count: > 0 })
        {
            // A reused mutant doesn't run, so it is neither warm-first nor off-flow this run: the cold-tail estimate,
            // the report's notes and the trace count only what runs.
            warmFirst.RemoveAll(m => reuse.Reused.Contains(m.Id));
            offFlow.RemoveAll(m => reuse.Reused.Contains(m.Id));
        }
        // Warm kills the history already saw on the same test: a repeat needs no clean replay, and
        // one read twice (off-flow, warm-first) no second reading. A type-init warm-first kill isn't read twice.
        var readTwice = offFlow.Concat(warmFirst).Select(m => m.Id).Where(id => !typeInitFirst.Contains(id))
            .ToHashSet();
        var killsSeenBefore = suiteHistory.KillsSeenBefore(warmCovered);
        var trustedKills = killsSeenBefore.Where(readTwice.Contains).ToHashSet();
        // Warm mutants last run saw survive: a kill now is read again in a fresh worker. Off-flow and
        // warm-first kills are read twice already. Type-init warm-first kills aren't, so they get this read as
        // any warm kill does: a fresh worker runs the type initializer again, with the mutant active.
        var survivedLastRun = suiteHistory.SurvivedLastRun(warmCovered, readTwice, survivorDecision);

        // Warm mutants the history saw killed under the same code and tests: a survivor now is read again in a fresh
        // worker. Warm-first survivors go on to a cold run anyway. A first-touch mutant left warm past the
        // reroute budget is matched on its first-touch mark, since its covering tests move between runs.
        var killedLastRun = suiteHistory.KilledLastRun(warmCovered);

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
            typeInitFirst: typeInitFirst,
            knownKillers: suiteHistory.KnownKillers,
            trustedKills: trustedKills,
            survivedLastRun: survivedLastRun,
            replayTrusted: killsSeenBefore,
            killedLastRun: killedLastRun,
            fileSiblings: fileSiblings,
            narrowed: reuse?.Narrowed,
            // Which of these the first-touch scan decides instead, only the second pass can say.
            awaitRecheck: pendingRecheck is null ? null : typeInitFirst)
        {
            // The host the workers really built, since a TUnit host can fall back to the MTP one.
            SharedFailuresOn = SharedFailureRecheck.OnFor(historyHost,
                EnvKnobs.SharedFailures.Value),
            FirstTouchLeftWarm = firstTouch.LeftWarm,
            // A lane spinning far above the cores the suite keeps busy: 0 when the coverage pass measured none.
            Spin = new SpinWatch(baseline.SuiteWallMs > 0
                ? baseline.SuiteCpu.TotalMilliseconds / baseline.SuiteWallMs
                : 0),
        };
        Warm = sweep;
        // The prediction's second term, said out loud. It is measured per run, so it is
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
        // A suite that writes into its own output folder: each warm worker gets a copy of its own, as every
        // cold one-shot and fresh worker always does, so what one process leaves there fails no other.
        if (suite.FolderWritesLine() is { } writesLine)
        {
            ui.Note(writesLine);
        }
        var copyFailureSaid = false;
        if (suite.CopyFailureLine() is { } failureLine)
        {
            ui.Note(failureLine);
            copyFailureSaid = true;
        }
        if (sweep.OverCeiling is { Count: > 0 } slow)
        {
            ui.Note($"  budget    : {slow.Count} test(s) measured too slow for the {plan.TimeoutSec}s --timeout ceiling "
                + $"(slowest {slow[0].Ms / 1000:F1}s, {coverage.Names.NameOf(slow[0].Uid)}); the ceiling is raised to 2× "
                + "their measured cost for the mutants they cover, so a slow test is not mistaken for a hang");
        }

        // The cold tail is the part of a run with the least to show for itself: N full-suite
        // subprocesses, no per-test progress, and — when one hangs — a wait measured in tens of
        // seconds while the mutant counter sits still. Say up front what it is going to cost, so a
        // slow tail reads as expected rather than as a hang.
        if (cold.Count + warmFirst.Count > 0)
        {
            // Two shapes of tail, and the difference is worth saying: where a killed mutant stops at
            // its first failing test, the deadline is the worst case rather than the expected one.
            // Two ways to get there — our own cold worker, or a bare exec whose runner
            // accepts a fail-fast option — and only the worker also carries the stall guard.
            var viaWorker = TestHostRegistry.Info(effHost).ColdViaWorker;
            // The exec's fail-fast only applies where the bare exec is what runs: a ColdViaWorker
            // host launches our own worker instead, whatever the test directory happens to carry.
            var stops = viaWorker || TestHostRegistry.ColdExecBailArgs(testDir).Length > 0
                ? "stops at first failure · "
                    + (viaWorker && coldBudget.StallMs > 0
                        ? $"{coldBudget.StallMs / 1000}s stall guard, "
                        : "")
                : "";
            ui.Note($"  {cold.Count} cold full-suite run(s){(warmFirst.Count > 0 ? $", plus any of {warmFirst.Count} warm-first survivors" : "")}, up to {plan.ColdSlots} at a time as CPU and memory allow: ~{coldBudget.EstimatedRunMs / 1000.0:F1}s each" +
                    $" · {stops}{coldBudget.DeadlineMs / 1000}s deadline, {coldBudget.HardKillMs / 1000}s hard kill");
        }

        // The tests the warm time goes to, last before the sweep so the live dashboard keeps it in view.
        if (WarmTimeShare.Note(sweep.TimeShareByClass(coverage), coverage.Names) is { } slowTests)
        {
            ui.Note(slowTests);
        }
        // And the slow tests no warm run sees, which the coverage pass and every cold run pay for.
        var idle = IdleTests.Find(coverage.CaseMs, coverage.Map.Values, u => WarmTimeShare.ClassOf(u, coverage));
        if (IdleTests.Note(idle, baseline.SuiteWallMs, cold.Count + warmFirst.Count > 0, coverage.Names)
            is { } idleTests)
        {
            ui.Note(idleTests);
        }
        // And what memory holds the lanes to, where it holds them down or could, with the class last run
        // found growing them.
        if (memory.Note() is { } memoryNote)
        {
            ui.Note(memoryNote);
        }

        var startLanes = covered.Growth is { StartLanes: > 0 } g
            ? Math.Max(plan.Workers, g.StartLanes)
            : plan.Workers;
        if (run is not null)
        {
            RunTrace.Event(run, "run.config",
                RunTrace.Field("requested_host", plan.Host ?? "auto"),
                RunTrace.Field("effective_host", baseline.WorkerHost ?? effHost),
                RunTrace.Field("lanes", startLanes),
                RunTrace.Field("lanes_target", covered.Growth?.Target ?? plan.Workers),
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
                RunTrace.Field("no_coverage_mutants", covered.NoCoverage),
                RunTrace.Field("reused_survivors", reuse?.Survivors ?? 0),
                RunTrace.Field("reused_hangs", reuse?.Hangs ?? 0),
                RunTrace.Field("narrowed_survivors", reuse?.Narrowed.Count ?? 0),
                RunTrace.Field("cold_mutants", cold.Count),
                RunTrace.Field("warm_first_mutants", warmFirst.Count),
                RunTrace.Field("off_flow_mutants", offFlow.Count));
        }

        // The cold tail runs as many at once as memory lets it once the lanes drain, not as the CPU would.
        var coldAlone = memory.ColdRunsAlone(plan.ColdSlots);
        var eta = new SweepEta(sweep.PredictedCosts(), cold.Count, coldBudget.EstimatedRunMs, coldAlone, plan.Time);
        ui.SweepStarted(warmCovered.Count, covered.NoCoverage, cold.Count, coldBudget.HardKillMs, eta);
        // 4. Cold phase: launched NOW so the subprocesses (JIT + full-suite runs, seconds
        // each) overlap the warm phase instead of trailing it serially. They share nothing
        // with the warm pool but CPU, and ColdAdmission keeps that from becoming a false hang.
        // The sweep whose lanes cold admission makes room for: this one, then the audit's. None between them,
        // which reserves every planned lane until the audit's start.
        var laneSweep = new StrongBox<WarmSweep?>(sweep);
        var coldAdmission = ColdAdmission.ForMachine(pool.Cpu, plan.Workers, memory,
            () => laneSweep.Value?.Lanes ?? new LaneCount(0, 0), plannedLanes: startLanes);
        // A mutant a warm lane sent on from a fresh worker says so: it isn't first-touch.
        Func<Mutant, string> route = m => VerdictReason.ColdRoute(m.MethodName == ".cctor", m.IsStaticInit,
            coverage.Map.TryGetValue(m.Id, out var u) && u.Contains(CoverageMap.Sentinel), m.IsLazyInit,
            freshInDoubt: sweep.KillRecheckCold.ContainsKey(m.Id), underTypeInit: covered.TypeInitFirst.Contains(m.Id));
        var coldPhase = RunTrace.Phase(run, "cold");
        // A known killer is tried alone only where a cold run costs well over the fresh worker that tries it: about
        // three worker starts (its own, the unmutated check's share, the run), and a miss pays for both: on a suite
        // with cheap cold runs, trying there costs CPU the warm lanes need.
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
            ? covered.Warm.Concat(cold)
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

        // Which fresh-worker try a cold mutant gets, if any. Decided before the try waits for a probe slot, so a
        // mutant that gets none goes straight on to its cold run instead of queueing behind the probes.
        Func<Mutant, Activity?, Func<Task<FreshKill?>>?>? freshKill = aloneKillers.Count == 0 && probeTests is null
            ? null
            : (m, span) =>
            {
                // A clean replay's fresh pass came here for the whole suite: a test that kills it alone in a
                // fresh worker, where nothing ran before it, isn't the question it was sent with.
                if (sweep.CleanReplayCold.ContainsKey(m.Id))
                {
                    span?.SetTag("probe", "clean-replay");
                    return null;
                }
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
                if (suiteHistory.SurvivedLast(m))
                {
                    span?.SetTag("probe", "survived last run");
                    return null;
                }
                // A warm-first survivor already passed its covering tests; the probe would mostly
                // rerun them to learn nothing, and its misses would shelve the probe for the rest.
                if (covered.Routes.WarmFirstRouted.Contains(m.Id))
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
        var coldTask = EndsPhase(ColdSweep.RunAsync(coldQueue.Reader, ui, pool, effHost, tests, testDir, plan.Selection, baseline.Passed,
            plan.ColdSlots, coldAdmission, coldBudget, ledger, route, abort.Token, trace: coldPhase, freshKill: freshKill,
            uidOfPrinted: name => coverage.Names.ResolvePrinted(name) is [var only] ? only : null), coldPhase);

        var warmPhase = RunTrace.Phase(run, "warm");
        sweep.TracePhase = warmPhase;
        sweep.LaneCeilingBytes = memory.LaneCeilingFor(startLanes);
        Task? recheckNotify = null;
        if (pendingRecheck is not null)
        {
            recheckNotify = pendingRecheck.Completion.ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully)
                {
                    return;
                }
                var resolved = covered.ResolveRecheck(t.Result);
                sweep.NotifyRecheck(resolved.ReroutedCold, resolved.Scan.LeftWarm,
                    resolved.Scan.Answer == RecheckAnswer.Failed);
            }, TaskScheduler.Default);
        }
        // Reserve one warm lane (and hold lane growth) while the background recheck runs on covWorker when -w was
        // pinned or the coverage pass used meaningful CPU; wait-bound suites scaled above the base lane count keep
        // all their starting lanes.
        var reserveLane = LaneSizing.ReserveLaneForRecheck(pendingRecheck is
            {
                IsCompleted: false
            }, startLanes, plan.Workers,
            plan.WorkersSet, baseline.SuiteCpu, TimeSpan.FromMilliseconds(baseline.SuiteWallMs));
        try
        {
            await sweep.RunAsync(
                startLanes,
                covered.Growth is { } growth && growth.Target > startLanes
                    ? growth with
                    {
                        ColdRunsLive = () => coldAdmission.Active + (pendingRecheck is { IsCompleted: false } ? 1 : 0),
                    }
                    : null,
                recheckNotify,
                reserveLane);
            if (pendingRecheck is not null)
            {
                await ReconcileRecheckAsync(pendingRecheck, recheckNotify!, sweep, coldQueue.Writer, warmById, ui,
                    abort.Token);
            }
        }
        finally
        {
            sweep.CloseRecheckNotifications();
            pendingRecheck?.Cancel();
            coldQueue.Writer.Complete();
            warmPhase?.Stop();
            laneSweep.Value = null;
        }
        TWarm = plan.Time.GetElapsedTime(runBegan);
        // The class that grew the lanes, now measured; the history keeps it for the next run's sizing.
        if (sweep.Memory.Note() is { } laneMemory)
        {
            ui.Note(laneMemory);
        }

        // 4b. Isolation audit: re-decide a slice of the warm verdicts in a second pass
        // whose lane composition differs, and diff. Runs before WarmPhaseDone so it still
        // overlaps the cold subprocesses. Its own cost is a separate phase row — folding it into
        // "warm" would misreport the per-mutant rate the warm lanes actually achieved.
        //
        // Warm-first mutants sit out the audit: the verdict a warm reading would be compared with
        // may be a cold run that replayed "*", or not decided yet, and neither says anything about
        // lane composition. So do the mutants a fresh read sent on to a cold run, for the same reason.
        var warmFirstIds = warmFirst.Select(m => m.Id).ToHashSet();
        (Audit, AuditRecycles) = await Rechecks.IsolationAuditAsync(
            pool,
            ui,
            coverage,
            warmCovered.Where(
                m => !warmFirstIds.Contains(m.Id) && !sweep.KillRecheckCold.ContainsKey(m.Id)
                    && !sweep.ReroutedCold.ContainsKey(m.Id)).ToList(),
            plan,
            baseline.SuiteWallMs,
            ledger,
            abort.Token,
            run,
            memory.LaneCeilingBytes,
            laneSweep);
        TAudit = plan.Time.GetElapsedTime(runBegan) - TWarm;

        coldAdmission.WarmFinished();
        ui.WarmPhaseDone();
        var coldOutcome = await coldTask;
        ColdOutcome = coldOutcome;
        var tColdDone = plan.Time.GetElapsedTime(runBegan);
        foreach (var note in sweep.Reads.Notes())
        {
            ui.Note(note);
        }

        // 4c. Hard kills held back as no verdict: every lane and cold run is done, so each is read alone.
        await Rechecks.HeldAloneAsync(
            sweep,
            pool,
            ui,
            coverage,
            plan,
            baseline.SuiteWallMs,
            ledger,
            abort.Token,
            run);

        // 4d. Kills taken as read with a failure a fresh worker later didn't repeat for another mutant.
        await Rechecks.SharedFailuresAsync(
            sweep,
            pool,
            ui,
            coverage,
            plan,
            baseline.SuiteWallMs,
            ledger,
            abort.Token,
            run);

        // 4e. Kills that say what a test also said when it failed with no mutant active.
        var soFar = plan.Time.GetElapsedTime(runBegan);
        await Rechecks.UnstableTestsAsync(sweep, pool, ui, coverage, plan, baseline, coldBudget, ledger,
            warmCovered, cold, coldAlone, TimeSpan.FromSeconds(Math.Max(60, soFar.TotalSeconds)), abort.Token, run);

        // 4f. Kills that name a snapshot file or a port in use may be another process's doing. Everything that could
        // have collided has finished, so decide them again (see Collisions).
        var verifyInMemoryOnly = baseline.Quirks.Any(q => q.Quirk == QuirkSwitches.VerifyUniquePrefix
            && q.Outcome == QuirkOutcome.Applied
            && q.Detail.Contains("(in-memory compare)", StringComparison.Ordinal))
            && !SnapshotFiles.HasOtherApprovalAssembly(testDir)
            && SnapshotFiles.VerifiedChanges(suite.SnapshotRoot, suite.VerifiedBefore).Count == 0;
        await Rechecks.CollisionKillsAsync(sweep, coldOutcome, pool, ui, coverage, plan, baseline.SuiteWallMs, baseline.Passed,
            effHost, tests, testDir, coldAdmission, coldBudget, ledger, route, plan.Time.GetElapsedTime(runBegan), warmFirstIds,
            offFlow.Select(m => m.Id).ToHashSet(), warmCovered, cold, eta, coldAlone, abort.Token, run,
            verifyInMemoryOnly);
        if (Collisions.Enabled && SnapshotFiles.RemoveLeftovers(
                suite.SnapshotRoot,
                suite.SnapshotsBefore) is > 0 and var removed)
        {
            ui.Note($"  snapshots : removed {removed} .received. file(s) this run left beside the tests");
        }
        // Left as they are: the user may have been editing them, and version control has the originals.
        if (SnapshotFiles.VerifiedChanges(suite.SnapshotRoot, suite.VerifiedBefore) is { Count: > 0 } changed)
        {
            sweep.ChangedSnapshots = changed;
            ui.Note($"  ! snapshots : {changed.Count} approved snapshot(s) changed while the run was on: "
                + string.Join(", ", changed.Take(5).Select(f => Path.GetRelativePath(suite.SnapshotRoot!, f)))
                + (changed.Count > 5 ? $", and {changed.Count - 5} more" : "")
                + ". If you didn't edit them, a mutant's output was accepted as approved: restore them, and don't trust "
                + "survivors their tests cover.");
        }
        // A copy that first failed during the sweep (a cold one-shot's, a fresh worker's) is said once it is over.
        if (!copyFailureSaid && suite.CopyFailureLine() is { } lateFailure)
        {
            ui.Note(lateFailure);
        }
        SweepEnd = plan.Time.GetElapsedTime(runBegan);
        TRecheck = SweepEnd.Value - tColdDone;
        await ui.SweepDone();
        SweepWall = SweepEnd.Value - SweepStart;
    }

    /// <summary>Waits for an overlapped second unmutated pass to finish, applies its routes and warnings, and
    /// reconciles any mutant that ran warm (or was reused) before the scan finished: budget-fitting first-touch
    /// mutants go to the still-open cold queue, over-budget warm survivors get their fresh first-touch read, and
    /// narrowed survivors re-run against all covering tests if the suite failed idempotence.</summary>
    private async Task ReconcileRecheckAsync(PendingRecheck pending, Task recheckNotify, WarmSweep sweep,
        ChannelWriter<Mutant> coldQueue, Dictionary<int, Mutant> warmById, RunUi ui, CancellationToken abort)
    {
        var outcome = await pending.Completion;
        // Wait for any mid-sweep notification to finish and close further notifications before reconciling coldQueue.
        await recheckNotify;
        sweep.CloseRecheckNotifications();
        var resolved = covered.ApplyRecheck(outcome, ui, abort.IsCancellationRequested);
        var ledger = suite.Ledger;

        void WithdrawReuse(int id)
        {
            if (Reuse is { } r && r.Reused.Remove(id))
            {
                Reuse = ledger.StatusOf(id) == MutantStatus.Survived
                    ? r with { Survivors = Math.Max(0, r.Survivors - 1) }
                    : r with { Hangs = Math.Max(0, r.Hangs - 1) };
            }
        }

        foreach (var m in resolved.ReroutedCold)
        {
            sweep.ReroutedCold.TryAdd(m.Id, 0);
            WithdrawReuse(m.Id);
            if (sweep.SentToCold.ContainsKey(m.Id))
            {
                // Its cold run counts as the reroute's now, not as its warm read's.
                sweep.UncountSentToCold(m.Id);
                continue;
            }
            if (!sweep.QueuedByRecheck.ContainsKey(m.Id))
            {
                sweep.HeldForAlone.TryRemove(m.Id, out _);
                sweep.CollisionKills.TryRemove(m.Id, out _);
                sweep.Unread.TryRemove(m.Id, out _);
                if (!abort.IsCancellationRequested)
                {
                    ledger.Record(m.Id, MutantStatus.Pending);
                    ui.ColdQueued(m);
                    coldQueue.TryWrite(m);
                }
            }
        }

        sweep.SetFirstTouchLeftWarm(resolved.Scan.LeftWarm);
        if (resolved.Scan.LeftWarm.Count > 0)
        {
            var lateLeftWarm = resolved.Scan.LeftWarm
                .Where(id => warmById.ContainsKey(id)
                    && !sweep.FirstTouchReadAttempted.ContainsKey(id)
                    && !sweep.SentToCold.ContainsKey(id)
                    && ledger.StatusOf(id) == MutantStatus.Survived)
                .Select(id => warmById[id])
                .ToList();
            foreach (var m in lateLeftWarm)
            {
                WithdrawReuse(m.Id);
            }
            if (lateLeftWarm.Count > 0)
            {
                await sweep.ReadLateFirstTouchAsync(lateLeftWarm, suite.Plan.Workers);
            }
        }

        if (resolved.Scan.Answer == RecheckAnswer.Failed)
        {
            var narrowedSurvivors = sweep.DecidedNarrowed()
                .Where(id => warmById.ContainsKey(id) && ledger.StatusOf(id) == MutantStatus.Survived)
                .Select(id => warmById[id])
                .ToList();
            if (narrowedSurvivors.Count > 0)
            {
                await sweep.RerunWidenedAsync(narrowedSurvivors, suite.Plan.Workers);
            }
        }
    }

    /// <summary>The suite's verdicts, frozen. A warm-first mutant that passed warm went on to a cold full-suite run,
    /// whose verdict doesn't depend on the lane, and a reused warm-first verdict was decided the same way in the run it
    /// came from.</summary>
    public RunOutcome Outcome(IReadOnlyList<Mutant> catalog) => suite.Ledger.Snapshot(catalog, LeftWarm());

    /// <summary>The first-touch mutants this suite's sweep left in a warm lane, less any a cold run went on to
    /// decide.</summary>
    public HashSet<int> LeftWarm() => covered.FirstTouch.LeftWarm
        .Where(id => !suite.KilledBefore.Contains(id) && !ColdOutcome.Ran.ContainsKey(id)
            && !(Reuse?.Reused.Contains(id) == true && covered.RouteOf.GetValueOrDefault(id) == HistoryRoute.WarmFirst))
        .ToHashSet();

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
}
