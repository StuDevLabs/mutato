using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Mutato.Cli.Coverage;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Setup;
using Mutato.Cli.Tracing;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Sweep;

/// <summary>The passes after the scoring sweep that read some of its mutants again: the isolation audit, the shared-failure
/// and snapshot rechecks, and the alone re-score of held kills.</summary>
internal static class Rechecks
{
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
    public static async Task<(IsolationAudit? Audit, WarmRecycles Recycles)> IsolationAuditAsync(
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
        return (IsolationAudit.Compare(sample, ledger, auditLedger), auditSweep.Runs.Recycles);
    }

    private const int ColdRecheckSlots = 4;

    /// <summary>The kills taken as read whose failure turned out suspect (<see cref="SharedFailures{T}"/>), each
    /// decided again in a fresh worker, on no more lanes than the sweep ran.</summary>
    public static async Task SharedFailuresAsync(WarmSweep sweep, WorkerPool pool, RunUi ui, CoverageData coverage,
        RunPlan plan, double suiteWallMs, VerdictLedger ledger, CancellationToken abort, Activity? run)
    {
        var suspects = sweep.SharedSuspects
            .Where(m => !sweep.ReroutedCold.ContainsKey(m.Id))
            .DistinctBy(m => m.Id)
            .OrderBy(m => m.Id)
            .ToList();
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
        await recheck.RunAsync(Math.Clamp(sweep.Runs.LanesMax, 1, suspects.Count));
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
    public static async Task HeldAloneAsync(WarmSweep sweep, WorkerPool pool, RunUi ui, CoverageData coverage,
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

        var began = plan.Time.GetTimestamp();
        using var phase = RunTrace.Phase(run, "alone");
        var noTest = held.Count(h => h.NoTest);
        var timedOut = held.Count(h => !h.Hard);
        var spun = held.Count(h => h.Spun);
        var kinds = new AloneRescoreTally(held.Count, noTest, 0, 0, 0, 0, 0, TimedOut: timedOut, Spun: spun).Kinds;
        ui.Note($"  alone     : re-scoring {held.Count} kill(s) on one lane with nothing else running — {kinds}, "
            + "beside other lanes …");
        var rescore = new WarmSweep(pool, ui, coverage, held.Select(h => h.M).ToList(), plan.TimeoutSec, suiteWallMs,
            abort, ledger, SweepKind.AloneRescore, knownKillers: AloneTestOrder(held))
        {
            TracePhase = phase,
            StreakExempt = held.Where(h => h.Spun).Select(h => h.M.Id).ToHashSet(),
        };
        await rescore.RunAsync(1);
        sweep.TakeTimeouts(rescore);
        var untaken = rescore.Untaken.Select(m => m.Id).ToHashSet();
        var unconfirmed = AloneRescore.LeavesUnconfirmed(rescore.StoppedOnHangs, abort.IsCancellationRequested)
            ? LeaveUnconfirmed(held, untaken, ledger)
            : 0;

        // Read: run alone. Not a mutant taken from the queue whose fresh worker didn't start, which never ran.
        var read = held.Where(h => !untaken.Contains(h.M.Id) && !rescore.AloneNotStarted.ContainsKey(h.M.Id)).ToList();
        var status = read.Select(h => ledger.StatusOf(h.M.Id)).ToList();
        // Killed alone by a failing test: not a hang (a deadline guard's kill included), a crash of the worker's own, or
        // an under-run, as the sweep counted them when it read them.
        var killed = status.Count(x => x == MutantStatus.Killed);
        sweep.AloneTally = new AloneRescoreTally(held.Count, noTest,
            Survived: status.Count(x => x == MutantStatus.Survived),
            TestKilled: killed - rescore.Runs.AloneHung - rescore.Runs.AloneCrashed - rescore.Runs.AloneUnderRan,
            HungAgain: rescore.Runs.AloneHung,
            Unscored: status.Count(x => x == MutantStatus.Pending),
            Unconfirmed: unconfirmed,
            NotRead: held.Count - read.Count - unconfirmed,
            Crashed: rescore.Runs.AloneCrashed,
            UnderRan: rescore.Runs.AloneUnderRan,
            TimedOut: timedOut,
            Spun: spun);
        ui.Note(
            $"  alone     : {sweep.AloneTally.Lead} in {plan.Time.GetElapsedTime(began).TotalSeconds:F1}s: {sweep.AloneTally.Outcome}");
    }

    /// <summary>The covering test each held kill overstayed or hit a deadline on, so the alone re-score runs it
    /// first instead of paying for unrelated earlier tests when a hang repeats.</summary>
    internal static Dictionary<int, string[]> AloneTestOrder(IEnumerable<HeldKill> held) =>
        held.Where(h => !string.IsNullOrEmpty(h.TriggerTest))
            .ToDictionary(h => h.M.Id, h => new[] { h.TriggerTest! });

    /// <summary>Records the held kills the alone pass stopped before reading (<paramref name="untaken"/>) as unconfirmed,
    /// and returns how many. They count in none of the sweep's timeout totals, which break down the kills in the score.
    /// </summary>
    internal static int LeaveUnconfirmed(IReadOnlyList<HeldKill> held, IReadOnlySet<int> untaken, VerdictLedger ledger)
    {
        var left = held.Where(h => untaken.Contains(h.M.Id)).ToList();
        foreach (var h in left)
        {
            ledger.Record(h.M.Id, h.Killed with { Unconfirmed = true });
        }

        return left.Count;
    }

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
    public static async Task SnapshotKillsAsync(WarmSweep sweep, ColdPhaseOutcome coldOutcome, WorkerPool pool,
        RunUi ui, CoverageData coverage, RunPlan plan, double suiteWallMs, int baselinePassed, string effHost, string tests, string testDir,
        ColdAdmission admission, ColdBudget budget, VerdictLedger ledger, Func<Mutant, string> route, TimeSpan runSoFar,
        IReadOnlySet<int> warmFirstIds, IReadOnlySet<int> offFlowIds, IReadOnlyList<Mutant> warmCovered,
        IReadOnlyList<Mutant> coldMutants, SweepEta eta, int freshSlots, CancellationToken abort, Activity? run,
        bool verifyInMemoryOnly = false)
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
            if (verifyInMemoryOnly)
            {
                return;
            }
            await SnapshotSurvivorsAsync(sweep, withdrawn, new HashSet<int>(), warmCovered, coldMutants, coverage,
                plan, budget, ledger, route, TimeSpan.FromSeconds(Math.Max(60, runSoFar.TotalSeconds)), ui, eta, freshSlots,
                abort);
            return;
        }

        var began = plan.Time.GetTimestamp();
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
        var warmTime = plan.Time.GetElapsedTime(began);

        // One at a time: these kills get no further recheck, so they mustn't be able to collide on a
        // .received. file the way the ones being re-decided here did.
        var owed = await ColdSweep.RunAsync(owedCold.Reader, ui, pool, effHost, tests, testDir, plan.Selection, baselinePassed,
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
        await ColdSweep.RunAsync(named, ui, pool, effHost, tests, testDir, plan.Selection, baselinePassed,
            Math.Min(ColdRecheckSlots, plan.ColdSlots), admission, budget, ledger, recheckRoute, abort, quiet: true,
            trace: phase);

        var unclear = unnamed.Concat(named.Where(m => ledger.StatusOf(m.Id) == MutantStatus.Killed)).ToList();
        var coldLimit = TimeSpan.FromSeconds(Math.Max(60, runSoFar.TotalSeconds));
        var coldStart = plan.Time.GetElapsedTime(began);
        var left = 0;
        foreach (var m in unclear)
        {
            if (abort.IsCancellationRequested || plan.Time.GetElapsedTime(began) - coldStart > coldLimit)
            {
                left++;
                continue;
            }

            await ColdSweep.RunAsync([m], ui, pool, effHost, tests, testDir, plan.Selection, baselinePassed, 1, admission, budget, ledger,
                recheckRoute, abort, quiet: true, trace: phase);
        }

        var overturned = warm.Concat(cold).Count(k => ledger.StatusOf(k.M.Id) == MutantStatus.Survived);
        ui.Note($"  snapshots : {overturned} of {warm.Count + cold.Count} survived, so another process caused those kills ({warmTime.TotalSeconds:F1}s warm, {(plan.Time.GetElapsedTime(began) - warmTime).TotalSeconds:F1}s cold)"
            + (left > 0
                ? $"; {left} cold kill(s) kept their reading, past the {coldLimit.TotalSeconds:F0}s limit"
                : ""));

        if (verifyInMemoryOnly)
        {
            ui.Note(
                "  snapshots : skipped survivor re-reads (Verify compares in memory before writing .received., so collisions cannot pass a failing mutant)");
            return;
        }

        // The warm kills and the cold ones run alone above were decided with nothing else running. A cold kill
        // overturned because its failing tests passed alone wasn't: the rest of its suite ran beside other lanes,
        // and a collision there could have passed the test that should kill it. Nor was a pass among the cold
        // suites run side by side.
        var settledAlone = warm.Select(k => k.M.Id).Concat(unclear.Select(m => m.Id)).ToHashSet();
        await SnapshotSurvivorsAsync(sweep, [.. warm, .. cold, .. withdrawn], settledAlone, warmCovered, coldMutants, coverage,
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
    private static async Task SnapshotSurvivorsAsync(WarmSweep sweep, IReadOnlyList<SnapshotKill> kills,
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

        var began = plan.Time.GetTimestamp();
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
                bool Stop() => abort.IsCancellationRequested || plan.Time.GetElapsedTime(began) > limit;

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
            + $"{killed} failed there, so a collision had passed them ({plan.Time.GetElapsedTime(began).TotalSeconds:F1}s)"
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
}
