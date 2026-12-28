using System.Diagnostics;
using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Tracing;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Sweep;

internal sealed partial class WarmSweep
{
    /// <summary>What a lane does once a mutant's read is over.</summary>
    private enum AfterRead : byte
    {
        /// <summary>Settled on an answered run: the worker it ended in is checked before the next mutant.</summary>
        CheckWorker,

        /// <summary>Left unscored, or settled on no answer with its worker replaced already.</summary>
        NextMutant,

        /// <summary>Its new and changed covering tests alone didn't decide it: it is read again with all of them, in a
        /// fresh worker.</summary>
        RunAllTests,

        /// <summary>No worker to carry on in, or the run is aborting: the lane ends.</summary>
        EndLane,
    }

    /// <summary>
    /// One mutant's read in a lane, in the order <see cref="DecideAsync"/> runs it: the first run, a carried failure
    /// redone, a kill's re-read and a survivor's fresh read (<see cref="RecheckPlan"/>), the clean replay, the
    /// shared-failure re-decision, the vetting of a fresh read's kill, and the verdict (<see cref="MutantDecision"/>).
    /// Then <see cref="KeepOrRecycleWorkerAsync"/> says whether the worker it ended in runs the next mutant.
    /// A phase that moves the mutant to a fresh worker returns false when none started: the mutant is left unscored
    /// and the lane ends.
    /// </summary>
    private sealed class MutantRead
    {
        private readonly WarmSweep sweep;
        private readonly Lane lane;
        private readonly Mutant m;
        private readonly bool quietUi;
        private readonly LaneQueue<QueuedMutant> requeueQueue;
        private readonly int attempt;
        private readonly string[] covering;
        // How many of its covering tests it leaves out, having survived them in an earlier run.
        private readonly int leftOut;
        private readonly MutantPriors priors;
        // When this mutant's read started, and what it took once it settled: its time stops there.
        private long readBegan;
        private TimeSpan? readTook;
        private Activity? span;

        // What the reading is asked for: its covering tests, or its file's for a file read.
        private BudgetedTests tests;

        // What the last run was asked for, which stays the file read's once a voided one hands back the warm pass.
        private BudgetedTests ran;

        // The worker the mutant runs in, what it held before, and what right after its last command there:
        // before any separate clean replay or fresh-worker move, so the pair comes from one process and from this
        // mutant's covering tests alone.
        private IWorker? sizedWorker;
        private (long Bytes, long PeakBytes)? sizeBefore, sizeAfter;

        // When the deciding run started. The drift watch measures that run alone, not the passed-count gate's
        // re-check, which doubles the wall without the worker having slowed at all, nor a control run after it.
        private long lastRunAt;
        private long lastRunMs;

        // The reading the verdict is settled on, and how the run that gave it ended: each recheck replaces them.
        private RunResult? res;
        private WorkerRun lastRun = new(null, Sent: false);

        // How the reading came about, and the same in words once it settles.
        private ReadingPath path;
        private string decidedBy = "";
        private SurvivorPlan survivor;

        // The warm pass a file read starts from, which stands again if the read's tests fail with no mutant active.
        private (RunResult? Result, BudgetedTests Tests) warmPass;
        private bool fileControlClean;

        private bool replayPassed, cleanReplayToCold;

        // The deciding run's failing test passed with no mutant active, right after it or alone in a new worker.
        private bool killVouched;

        // The test whose replay failed with no mutant active after a kill decided fresh: the mutant poisoned its
        // worker, which goes before the next mutant runs in it.
        private string? poisonedBy;

        private FreshReadEnd freshEnd;
        private bool freshReadToCold, unreachedFreshToCold, freshUnvetted;
        private Settlement? settled;

        private TimeProvider Time => sweep.pool.Time;

        public MutantRead(WarmSweep sweep, Lane lane, Mutant m, bool quietUi = false,
            LaneQueue<QueuedMutant>? requeueQueue = null, int attempt = 0)
        {
            this.sweep = sweep;
            this.lane = lane;
            this.m = m;
            this.quietUi = quietUi || sweep.auditPass;
            this.requeueQueue = requeueQueue ?? sweep.queue;
            this.attempt = attempt;
            covering = sweep.CoveringOf(m);
            leftOut = sweep.RunsNarrowed(m) ? sweep.allCovering(m).Length - covering.Length : 0;
            priors = sweep.priors.Of(m.Id, sweep.FirstTouchLeftWarm, sweep.baseline.OffFlow);
            tests = ran = sweep.budget.For(covering);
            path = new ReadingPath(sweep.sweepKind);
        }

        // A warm survivor's fresh read, of whichever kind.
        private bool FreshRead => path.IsSurvivorRead;
        private bool UnreachedRecheck => survivor.Read == SurvivorRead.Unreached;
        private bool FirstTouchRead => survivor.Read == SurvivorRead.FirstTouch;
        private bool FileRead => survivor.FileRead;

        public async Task<AfterRead> DecideAsync()
        {
            Start();
            if (!await StartInFreshWorkerIfDueAsync())
            {
                return AfterRead.EndLane;
            }

            // Nothing ran in this worker before this mutant: what its tests find cached, the mutant built.
            // Cleared inside RunGatedAsync if the passed-count gate retries in the same worker.
            path = path with { FirstInWorker = lane.IsFresh };
            SizeBefore();
            if (!await ReadAsync(cleanReplay: CanInlineReplayFirst(path.FirstInWorker), first: true)
                || !await RedoCarriedFailureAsync())
            {
                return AfterRead.EndLane;
            }

            PlanKillReread(path.FirstInWorker);
            if (!await RereadKillOfLastSurvivorAsync())
            {
                return AfterRead.EndLane;
            }

            PlanSurvivorRead(path.FirstInWorker);
            if (!await ReadSurvivorFreshAsync()
                || !await RereadKillFreshAsync()
                || !await ReplayKillerCleanAsync()
                || !await RedecideSharedFailureAsync()
                || !await VetFreshReadAsync())
            {
                return AfterRead.EndLane;
            }

            return leftOut > 0 && !NarrowedStands() ? LeaveNarrowed() : await SettleAsync();
        }

        /// <summary>First-touch fresh read for a mutant that already survived warm before an overlapped recheck
        /// identified it as first-touch over budget. Skips spawning a worker when the read is off or shelved.</summary>
        public async Task<AfterRead> DecideLateFirstTouchAsync()
        {
            Start();
            res = new RunResult(m.Id, covering.Length, 0, Cancelled: false);
            PlanSurvivorRead(ranFresh: false);
            if (!FreshRead)
            {
                span?.Stop();
                return AfterRead.NextMutant;
            }

            if (!await ReadSurvivorFreshAsync()
                || !await ReplayKillerCleanAsync()
                || !await VetFreshReadAsync())
            {
                return AfterRead.EndLane;
            }

            // The next read starts a worker of its own, so the lane goes on even when this one ended its worker.
            await SettleAsync();
            return AfterRead.NextMutant;
        }

        private bool NarrowedStands() =>
            MutantDecision.NarrowedStands(res, tests.Count, FreshReadFlags().ToCold || cleanReplayToCold, killVouched);

        // Left unscored for the read with every covering test; for good when the run is aborting.
        private AfterRead LeaveNarrowed()
        {
            var aborting = sweep.abort.IsCancellationRequested;
            sweep.ledger.Record(m.Id, MutantStatus.Pending, ReadMs);
            TraceVerdict(MutantStatus.Pending, aborting ? "narrowed-aborted" : "narrowed-in-doubt",
                res?.Passed ?? 0, res?.Failed ?? 0);
            if (!aborting)
            {
                return AfterRead.RunAllTests;
            }

            // Its worker answered nothing, or may hold what failed the mutant, and no other mutant runs after it.
            lane.Worker.Kill("abort");
            return AfterRead.EndLane;
        }

        // What a hang's deciding run is measured against: its tests' own time, when the coverage pass measured all of
        // them. 0 (unknown) never counts a hang as far past it.
        private long ExpectedMs =>
            sweep.budget.TryPredictedMs(ran.Uids, out var ms) ? Math.Max(1, (long)Math.Round(ms)) : 0;

        private int? OverstayOverrun() =>
            sweep.budget.TryOverstayOverrun(covering, tests.TimeoutMs, out var o) ? o : null;

        private void Start()
        {
            sweep.BudgetOf[m.Id] = tests.TimeoutMs;
            span = RunTrace.WarmMutant(
                sweep.TracePhase,
                m,
                lane.Number,
                sweep.SweepTag,
                tests.TimeoutMs,
                tests.InactivityMs,
                tests.EnvelopeCeiling,
                covering.Length,
                sweep.budget.PredictedMs(covering));
            if (!quietUi)
            {
                sweep.ui.WarmStarted(lane.Number, m);
            }

            readBegan = Time.GetTimestamp();
            lastRunAt = Time.GetTimestamp();
        }

        // A shared-failure recheck, and the alone re-score, decide each mutant where nothing has run
        // before it: a lane's first worker is, any later one is replaced first.
        private async Task<bool> StartInFreshWorkerIfDueAsync()
        {
            if (!sweep.FreshEach || lane.IsFresh
                || await MoveToFreshWorkerAsync(sweep.SweepTag))
            {
                return true;
            }

            if (sweep.sweepKind == SweepKind.AloneRescore)
            {
                sweep.AloneNotStarted.TryAdd(m.Id, 0);
            }

            return false;
        }

        private void ObserveMutant()
        {
            if (!sweep.auditPass && sizeBefore is { } ran && sizeAfter is { } after)
            {
                sweep.Memory.Observe(m.Id, ran, after, sweep.classesOf(m));
            }
        }

        private bool AllReplayable() =>
            sweep.replayable.IsEmpty || tests.Tests.All(t => sweep.replayable.GetValueOrDefault(t.Uid, true));

        // Request an inline clean-replay on the first warm reading only when a clean kill here would actually be
        // replayed (not re-read fresh first, not already trusted by history, and no covering test known unreplayable).
        private bool CanInlineReplayFirst(bool ranFresh) =>
            CleanReplayOn && sweep.ChecksReadings
            && (ranFresh || (!priors.RereadsAnyKill(covering.Length) && !priors.SurvivedLastRun))
            && ((ranFresh && priors.SurvivedLastRun)
                || !priors.KillSeenBefore)
            && AllReplayable();

        // Request an inline clean-replay on a fresh re-read whenever clean-replay is on and all covering tests are
        // replayable: a fresh kill is never skipped by history trust.
        private bool CanInlineReplayFresh() =>
            CleanReplayOn && sweep.ChecksReadings && AllReplayable();

        // No RES (null) is hard-killed when the read settles, and the worker replaced.
        private async Task<RunResult?> RunOnceAsync(bool cleanReplay = false)
        {
            ran = tests;
            lastRun = await sweep.RunOnAsync(lane.Worker, m.Id, tests, span, lane.Number,
                cleanReplay: cleanReplay);
            var result = lastRun.Answer;
            if (result is { CleanReplay: { } inline })
            {
                // The drift watch times the deciding run alone: an inline replay after it isn't the worker slowing.
                lastRunAt += (long)(inline.Ms * Time.TimestampFrequency / 1000.0);
            }
            if (!sweep.auditPass && result is { CarriedFrom: 0 } && result.Killer is { } by)
            {
                sweep.TallyKiller(m, by);
            }

            return result;
        }

        // One reading of the mutant: its tests' run in this worker, or in a new one when this one ended before any of them
        // started. What ran there before did that, not this mutant: a thread it left behind crashed the process, or the
        // machine killed it. False when no new worker started or that one was gone too, and the mutant stays unscored.
        // first: the mutant's first reading, the only one in a worker others may have run in. Every later one has a worker
        // to itself, where a crash before the first test is the mutant's own.
        private async Task<bool> ReadAsync(bool cleanReplay, bool retryUnderRun = true, bool first = false)
        {
            var ranBefore = first && !path.FirstInWorker;
            res = await RunGatedAsync(retryUnderRun, cleanReplay);
            if (sweep.abort.IsCancellationRequested || !EndedBeforeItsTests(ranBefore))
            {
                return true;
            }

            await RefuseOnHostErrorAsync();
            if (!await MoveToFreshWorkerAsync("worker-gone"))
            {
                return false;
            }

            path = path with { FirstInWorker = first || path.FirstInWorker, AfterWorkerDied = true };
            res = await RunGatedAsync(retryUnderRun, CanInlineReplayFresh());
            if (lastRun.Sent)
            {
                return true;
            }

            lane.Worker.Kill("worker-gone");
            sweep.ledger.Record(m.Id, MutantStatus.Pending, ReadMs);
            span?.Stop();
            return false;
        }

        // Known for sure when the worker didn't take the run; otherwise only from one that reports progress.
        private bool EndedBeforeItsTests(bool ranBefore) =>
            res is null
            && (!lastRun.Sent
                || (ranBefore && lane.Worker.ReportsProgress && !lastRun.TestStarted
                    && lane.Worker.ExitCodeWithin(WarmKills.CrashExitWaitMs) is not null));

        // Passed-count gate: before trusting a would-be Survivor, the
        // covering tests must actually have run. A completed zero-failure run that
        // matched fewer tests than covered the mutant is re-run ONCE for a definitive
        // count — a transient drop then heals, while a persistent shortfall (real
        // test-id drift) is scored when the read settles, never a clean survivor.
        // A first-touch file read isn't re-run in its worker: the tests already ran there, and in an order-dependent
        // suite running them twice can fail with no mutant. Its under-run goes to a cold full-suite run instead.
        private async Task<RunResult?> RunGatedAsync(bool retryUnderRun = true, bool cleanReplay = false)
        {
            killVouched = false;
            var once = await RunOnceAsync(cleanReplay);
            if (retryUnderRun && once is { } first && first.UnderRan(tests.Count))
            {
                // A retry runs a second time in the same worker, so its reading is no longer the worker's first.
                path = path with { FirstInWorker = false };
                Interlocked.Increment(ref sweep.Runs.Requeued);
                // That first result is itself a completed-but-unmeasurable run, so it breaks
                // any timeout burst before the re-check begins: this worker plainly still
                // finishes work, and without this a re-check that times out could combine
                // with timeouts from BEFORE the completed run and fire a false recycle.
                lane.Drift.CompletedUnmeasurable();
                lastRunAt = Time.GetTimestamp();
                once = await RunOnceAsync(cleanReplay);
            }

            sizeAfter = ReferenceEquals(lane.Worker, sizedWorker) && lane.Worker.Usage() is { } u
                ? (u.Bytes, u.PeakBytes)
                : null;
            return once;
        }

        private void SizeBefore()
        {
            sizedWorker = lane.Worker;
            sizeAfter = null;
            // So the peak read after the mutant is the mutant's own, not the worker's over its life.
            lane.Worker.ResetPeak();
            sizeBefore = lane.Worker.Usage() is { } u ? (u.Bytes, u.PeakBytes) : null;
            if (!sweep.auditPass && sizeBefore is { } fresh && !ReferenceEquals(lane.Worker, lane.LastSized))
            {
                sweep.Memory.ObserveFresh(fresh.Bytes);
            }

            lane.LastSized = lane.Worker;
        }

        // Retire this worker and carry on in a fresh one, where no earlier mutant has run.
        // False when there is no fresh one to carry on in, and the mutant stays unscored.
        // The mutant's reading in the worker it ran in is kept before that one goes; the fresh one is
        // read again if it reruns the mutant, and not at all (runsMutant: false) if it only checks a test
        // with no mutant active.
        private async Task<bool> MoveToFreshWorkerAsync(string why, bool runsMutant = true)
        {
            if (sizedWorker is not null && ReferenceEquals(lane.Worker, sizedWorker))
            {
                ObserveMutant();
            }

            sizedWorker = null;
            sizeBefore = sizeAfter = null;

            if (!await lane.ReplaceWorkerAsync(why, midMutant: true))
            {
                sweep.ledger.Record(m.Id, MutantStatus.Pending, ReadMs);
                span?.Stop();
                return false;
            }

            if (runsMutant)
            {
                SizeBefore();
            }
            else
            {
                lane.LastSized = lane.Worker;
            }

            lastRunAt = Time.GetTimestamp();
            return true;
        }

        // Carried-exception contamination: the run failed, and an exception it threw was
        // first thrown in an EARLIER run in this worker, usually another mutant's — a
        // cached failure, so the reading belongs to that run, not this one. Retire the worker (its cache is
        // poisoned for every later mutant too) and re-decide this mutant immediately in a
        // fresh one, where it is the first toucher. Not a requeue: the tail of the shared
        // queue lands on another warm lane, which has likely cached the same failure.
        private async Task<bool> RedoCarriedFailureAsync()
        {
            if (!RecheckPlan.IsCarried(res))
            {
                return true;
            }

            path = path with { CarriedFrom = res!.Value.CarriedFrom };
            Interlocked.Increment(ref sweep.Reads.Redecided.Carried);
            if (!sweep.auditPass && Interlocked.Exchange(ref sweep.carriedWarned, 1) == 0)
            {
                sweep.ui.Note(
                    $"  ! lane {lane.Number}: mutant #{m.Id} failed on an exception first thrown in an earlier run of mutant #{path.CarriedFrom} — a failure cached in this worker. The worker is replaced and the mutant re-decided in the fresh one.");
            }

            if (!await MoveToFreshWorkerAsync("carried-exception"))
            {
                return false;
            }

            if (!await ReadAsync(cleanReplay: CanInlineReplayFresh()))
            {
                return false;
            }

            if (res.AllPassed(tests.Count))
            {
                Interlocked.Increment(ref sweep.Reads.Redecided.CarriedOverturned);
            }

            return true;
        }

        private void PlanKillReread(bool ranFresh)
        {
            var seenBefore = RecheckPlan.SeenBefore(res, priors);
            if (seenBefore && (priors.RereadKill || priors.WarmFirst))
            {
                Interlocked.Increment(ref sweep.Reads.History.Trusted);
            }

            var (reread, alreadyFresh) = RecheckPlan.PlanKill(res, priors, path.CarriedFrom > 0, ranFresh,
                sweep.abort.IsCancellationRequested);
            path = path with { TrustedKill = seenBefore, Reread = reread, AlreadyFresh = alreadyFresh };
        }

        private async Task<bool> RereadKillOfLastSurvivorAsync()
        {
            if (path.Reread != KillReread.Survivor)
            {
                return true;
            }

            Interlocked.Increment(ref sweep.Reads.History.Survivors);
            if (!await MoveToFreshWorkerAsync("survivor-recheck"))
            {
                return false;
            }

            RunKillerFirst();

            if (!await ReadAsync(cleanReplay: CanInlineReplayFresh()))
            {
                return false;
            }

            if (res.NothingFailed)
            {
                Interlocked.Increment(ref sweep.Reads.History.SurvivorsOverturned);
            }

            return true;
        }

        /// <param name="ranFresh">The first reading ran in a worker nothing ran in before, as it was before any
        /// recheck moved the mutant.</param>
        private void PlanSurvivorRead(bool ranFresh)
        {
            if (priors.FirstTouchLeftWarm)
            {
                sweep.FirstTouchReadAttempted.TryAdd(m.Id, 0);
            }
            var firstTouchShelved = priors.FirstTouchLeftWarm && sweep.firstTouchShelf.IsShelved(FileOf(m));
            survivor = RecheckPlan.ForSurvivor(res, tests.Count, priors, sweep.ChecksReadings, path.CarriedFrom > 0, ranFresh,
                sweep.abort.IsCancellationRequested, UnreachedRecheckOn, FirstTouchReadOn, covering,
                () => sweep.FileTests(m), firstTouchShelved);
            path = path with { Survivor = survivor.Read };
            if (survivor.Unread)
            {
                // Kept out of the history, so a later run reads it rather than reusing a pass that tested nothing.
                sweep.Doubts.Unread.TryAdd(m.Id, 0);
            }

            if (survivor.FirstTouchShelved)
            {
                Interlocked.Increment(ref sweep.Reads.FirstTouch.Shelved);
                span?.SetTag("first_touch_read_shelved", true);
            }

            if (UnreachedRecheck)
            {
                Interlocked.Increment(ref sweep.Reads.Unreached.Rechecks);
                if (res!.Value.Reach.NeverRan)
                {
                    Interlocked.Increment(ref sweep.Reads.Unreached.Never);
                }
            }

            warmPass = (res, tests);
            if (survivor.FileTests is { } fileSet)
            {
                if (FirstTouchRead)
                {
                    Interlocked.Increment(ref sweep.Reads.FirstTouch.Reads);
                }

                if (fileSet.Length > tests.Count)
                {
                    Interlocked.Increment(ref sweep.Reads.FirstTouch.Widened);
                }

                // The file's order for every file read, so its control runs the same tests in the same order.
                tests = sweep.budget.For(fileSet);
                span?.SetTag("first_touch_read", tests.Count);
            }
        }

        private async Task<bool> ReadSurvivorFreshAsync()
        {
            if (!FreshRead)
            {
                return true;
            }

            if (!UnreachedRecheck && !FirstTouchRead)
            {
                Interlocked.Increment(ref sweep.Reads.History.Kills);
            }

            if (!await MoveToFreshWorkerAsync(FirstTouchRead ? "first-touch-read"
                    : UnreachedRecheck ? "unreached-recheck" : "kill-recheck"))
            {
                return false;
            }

            if (!await ReadAsync(cleanReplay: CanInlineReplayFresh(), retryUnderRun: !FileRead))
            {
                return false;
            }

            if ((UnreachedRecheck || FirstTouchRead) && res.NothingFailed && res is { Reach.NeverRan: true })
            {
                Interlocked.Increment(ref FirstTouchRead ? ref sweep.Reads.FirstTouch.Never
                    : ref sweep.Reads.Unreached.FreshNever);
            }

            return true;
        }

        private async Task<bool> RereadKillFreshAsync()
        {
            if (path.Reread is not (KillReread.WarmFirst or KillReread.OffFlow))
            {
                return true;
            }

            var warmFirst = path.Reread == KillReread.WarmFirst;
            if (warmFirst && CleanReplayOn && sweep.ChecksReadings && res.ReplayableKiller is { } killer
                && CanReplay(killer))
            {
                if (await ReplayCleanOrConsumeAsync(killer) && await ConfirmsWarmFirstKillAsync(killer))
                {
                    replayPassed = true;
                    path = path with { Reread = KillReread.None };
                    return true;
                }
            }

            Interlocked.Increment(ref warmFirst ? ref sweep.Runs.WarmFirstRechecks : ref sweep.Runs.OffFlowRechecks);
            if (!await MoveToFreshWorkerAsync(warmFirst ? "warm-first-recheck" : "off-flow-recheck"))
            {
                return false;
            }

            var firstKiller = res.Killer;
            RunKillerFirst();

            if (!await ReadAsync(cleanReplay: CanInlineReplayFresh()))
            {
                return false;
            }

            if (!warmFirst)
            {
                CountOffFlowReread(firstKiller);
            }

            return true;
        }

        private void CountOffFlowReread(string? firstKiller)
        {
            if (res.AllPassed(tests.Count))
            {
                Interlocked.Increment(ref sweep.Runs.OffFlowPassed);
            }
            else if (res.Killer is not { } killer)
            {
                Interlocked.Increment(ref sweep.Runs.OffFlowNoKiller);
            }
            else
            {
                Interlocked.Increment(ref killer == firstKiller ? ref sweep.Runs.OffFlowSameKiller
                    : ref sweep.Runs.OffFlowOtherKiller);
            }
        }

        // Clean replay (KillTrust.Replay): the kill's failing test runs again in this worker with no mutant active.
        private async Task<bool> ReplayKillerCleanAsync()
        {
            if (replayPassed || !CleanReplayOn || !sweep.ChecksReadings || sweep.abort.IsCancellationRequested)
            {
                return true;
            }

            switch (KillTrust.Replay(res, path, priors, CanReplay))
            {
                case ReplayStep.None:
                    return true;
                case ReplayStep.Trusted:
                    // One the history trusted on its first reading is counted there.
                    if (!path.TrustedKill)
                    {
                        Interlocked.Increment(ref sweep.Reads.Replay.Trusted);
                        path = path with { TrustedKill = true };
                    }

                    return true;
                case ReplayStep.MoveFirst:
                    RunKillerFirst();
                    path = path with { AfterOverstay = true };
                    return await RedecideAfterReplayAsync("overstay-after-kill");
            }

            var killer = res.Killer!;
            if (await ReplayCleanOrConsumeAsync(killer))
            {
                replayPassed = true;
                return true;
            }

            if (path.ReadFresh)
            {
                Poisons(killer);
                return true;
            }

            Interlocked.Increment(ref sweep.Reads.Replay.Fails);
            path = path with { AfterFailedReplay = true };
            return await RedecideAfterReplayAsync("clean-replay-failed");
        }

        private async Task<bool> RedecideAfterReplayAsync(string why)
        {
            if (!await MoveToFreshWorkerAsync(why))
            {
                return false;
            }

            if (!await ReadAsync(cleanReplay: CanInlineReplayFresh()))
            {
                return false;
            }

            switch (KillTrust.After(res, tests.Count))
            {
                case AfterReplay.InDoubt when sweep.CanSendCold:
                    cleanReplayToCold = true;
                    break;
                case AfterReplay.InDoubt:
                    Interlocked.Increment(ref sweep.Reads.Replay.Overturned);
                    break;
                case AfterReplay.ReplayAgain when !sweep.abort.IsCancellationRequested:
                    await RecycleIfPoisonedAsync();
                    break;
            }

            return true;
        }

        // A kill decided in a fresh worker stands, but a replay of its test that fails with no mutant active means the
        // mutant poisoned this worker, which goes before the next mutant inherits it.
        private async Task RecycleIfPoisonedAsync()
        {
            if (res.ReplayableKiller is { } killer && CanReplay(killer) && !await ReplayCleanOrConsumeAsync(killer))
            {
                Poisons(killer);
            }
        }

        private void Poisons(string killer)
        {
            Interlocked.Increment(ref sweep.Reads.Replay.Recycles);
            poisonedBy = killer;
        }

        private bool CanReplay(string test) => sweep.replayable.GetValueOrDefault(test, true);

        // The next run asks first for the test that failed this one, so a kill that repeats is quick.
        private void RunKillerFirst()
        {
            if (res.Killer is { } killer)
            {
                tests = tests.StartingWith(killer);
            }
        }

        // Consumes the worker's inline clean-replay outcome when the deciding RUN already ran it; otherwise falls back
        // to a separate RUN 0 in this worker.
        private async Task<bool> ReplayCleanOrConsumeAsync(string killer)
        {
            if (res is { CleanReplay: { } inline } ran)
            {
                Interlocked.Increment(ref sweep.Reads.Replay.Replays);
                Interlocked.Add(ref sweep.Reads.Replay.Ms, (long)Math.Round(inline.Ms));
                if (!inline.Passed)
                {
                    // It doesn't say how it failed: most likely as the run just before it did.
                    sweep.Unmutated.ReplayFailed(killer, ran);
                }
                return killVouched = inline.Passed;
            }

            return killVouched = await ReplaysCleanAsync(killer);
        }

        // The failing test alone, with no mutant active, in this worker: true when it passed there.
        private async Task<bool> ReplaysCleanAsync(string killer)
        {
            Interlocked.Increment(ref sweep.Reads.Replay.Replays);
            var replayStart = Time.GetTimestamp();
            var (clean, _) = await sweep.RunOnAsync(
                lane.Worker,
                0,
                tests.Only(killer),
                span,
                alone: "clean-replay");
            Interlocked.Add(ref sweep.Reads.Replay.Ms, (long)Time.GetElapsedTime(replayStart).TotalMilliseconds);
            // The drift watch times the deciding run alone: a replay after it isn't the worker slowing.
            lastRunAt += Time.GetTimestamp() - replayStart;
            if (clean is null && !sweep.abort.IsCancellationRequested)
            {
                await RefuseOnHostErrorAsync();
                if (leftOut == 0)
                {
                    sweep.MarkDecidedFull(m.Id);
                }
            }

            if (clean is { Failed: > 0, Cancelled: false } failed)
            {
                sweep.Unmutated.ReplayFailed(killer, failed);
            }

            return clean.AllPassed(1);
        }

        // After a warm-first kill's clean replay passes, run the killer once more with this mutant active in the same
        // worker. One-shot state left behind by an earlier mutant was cleared by the first failing run and the passing
        // clean replay, so only a kill this mutant itself reproduces fails again here; anything else falls through to
        // the fresh-worker recheck.
        private async Task<bool> ConfirmsWarmFirstKillAsync(string killer)
        {
            if (sweep.abort.IsCancellationRequested)
            {
                return false;
            }

            var confirmStart = Time.GetTimestamp();
            var (confirm, _) = await sweep.RunOnAsync(
                lane.Worker,
                m.Id,
                tests.Only(killer),
                span,
                alone: "warm-first-confirm",
                cleanReplay: true);
            // The drift watch times the deciding run alone: a confirmation rerun isn't the worker slowing.
            lastRunAt += Time.GetTimestamp() - confirmStart;
            if (confirm is null && !sweep.abort.IsCancellationRequested)
            {
                await RefuseOnHostErrorAsync();
            }

            if (confirm is not { CarriedFrom: 0 } confirmed || confirm.ReplayableKiller != killer)
            {
                return false;
            }

            // Verify the worker is still clean after the confirmation run so unchecked mutant state cannot
            // carry over to the next mutant in this worker (never reusing res.CleanReplay from before).
            if (confirmed.CleanReplay is { } inline)
            {
                Interlocked.Increment(ref sweep.Reads.Replay.Replays);
                Interlocked.Add(ref sweep.Reads.Replay.Ms, (long)Math.Round(inline.Ms));
                if (!inline.Passed)
                {
                    // It doesn't say how it failed: most likely as the run just before it did.
                    sweep.Unmutated.ReplayFailed(killer, confirmed);
                }
                return killVouched = inline.Passed;
            }

            return killVouched = await ReplaysCleanAsync(killer);
        }

        // A failure another mutant's kill already had word for word: the same test, the same whole message, from another
        // file or this worker (KillTrust.Shared). Such a kill is re-decided in a fresh worker, and the fresh reading
        // says whether the failure can be trusted (SharedFailures). MUTATO_SHARED_FAILURES=0 turns it off.
        private async Task<bool> RedecideSharedFailureAsync()
        {
            if (!sweep.SharedFailuresOn || sweep.sweepKind != SweepKind.Scoring
                || m.Source?.File is not { } file
                || res.AssertingKiller is not { } killer || res is not { MessageHash: { } message })
            {
                return true;
            }

            var step = KillTrust.Shared(path, poisoned: poisonedBy is not null);
            if (sweep.abort.IsCancellationRequested)
            {
                // No fresh worker on the way out. A kill with a failure already in doubt goes with the ones
                // handed back, which the run withdraws, so it is left unscored rather than Killed.
                if (step == SharedStep.Compare
                    && sweep.sharedFailures.TakeOnAbort(killer, message, m, file, lane.Worker.TraceId))
                {
                    sweep.Doubts.SharedSuspects.Add(m);
                }

                return true;
            }

            if (step == SharedStep.Vouch)
            {
                sweep.sharedFailures.Vouch(killer, message);
            }

            if (step != SharedStep.Compare
                || !sweep.sharedFailures.Redecide(killer, message, m, file, lane.Worker.TraceId))
            {
                return true;
            }

            Interlocked.Increment(ref sweep.Reads.Redecided.Shared);
            path = path with { AfterSharedFailure = true };
            if (!await MoveToFreshWorkerAsync("shared-failure"))
            {
                return false;
            }

            if (!await ReadAsync(cleanReplay: CanInlineReplayFresh()))
            {
                return false;
            }

            if (res.AllPassed(tests.Count))
            {
                Interlocked.Increment(ref sweep.Reads.Redecided.SharedOverturned);
                foreach (var taken in sweep.sharedFailures.Overturned(killer, message))
                {
                    sweep.Doubts.SharedSuspects.Add(taken);
                }
            }
            else if (res.Killer == killer && res is { MessageHash: { } again } && again == message)
            {
                sweep.sharedFailures.Vouch(killer, message);
            }

            if (CleanReplayOn && !sweep.abort.IsCancellationRequested)
            {
                await RecycleIfPoisonedAsync();
            }

            return true;
        }

        // The fresh read of a survivor is the one fresh reading that turns a warm pass into a kill, so its
        // kill stands only with a run that shows the test needed the mutant. A clean replay that passed in this
        // worker shows it. One that failed, or didn't run, can't: the mutant may have built a cache in this worker
        // (the first-touch case the read exists for), or the test may fail alone in a fresh worker whatever runs
        // (it needs a sibling's setup). The clean-replay vet tells them apart, and decides the kill here rather
        // than after it: the test alone, twice, in a new worker with no mutant active, once per test per run. A
        // test that fails there leaves the mutant to a cold full-suite run.
        // Anything else the read ends in after a warm pass (a failure no test is named for, a timeout, an
        // under-run, no answer at all) has no test to check, so it can't stand as a kill either.
        private async Task<bool> VetFreshReadAsync()
        {
            freshEnd = FreshRead
                ? MutantDecision.FreshRead(res, tests.Count)
                : FreshReadEnd.Passed;
            freshReadToCold = FreshRead && sweep.CanSendCold
                && freshEnd == FreshReadEnd.Unvouched;
            // An unreached survivor whose point didn't run in the fresh worker either: no cache explains
            // that, so its covering tests are the wrong ones, and passing them again tested nothing. The coverage
            // pass credited the point to them, but it ran under another test, or only after one: a host that
            // reported test boundaries late (NUnit3TestAdapter 3.10 charged a test's hits to the one before it), or
            // a test that reaches the code only when another ran first. Only the whole suite runs what reached it.
            unreachedFreshToCold = sweep.CanSendCold
                && (survivor.UnreachedFirstFresh
                    || (UnreachedRecheck && freshEnd == FreshReadEnd.Passed && res is { Reach.NeverRan: true }));
            freshReadToCold |= unreachedFreshToCold;
            if (FreshRead && sweep.CanSendCold
                && freshEnd == FreshReadEnd.NamedKill && res is { KilledBy: { } recheckKiller }
                && (!replayPassed || KillRecheckControlFails)
                && !await VetKillerAloneAsync(recheckKiller))
            {
                return false;
            }

            var controlPending = false;
            if (FreshRead && !freshReadToCold && FileRead && !sweep.abort.IsCancellationRequested
                && freshEnd == FreshReadEnd.NamedKill)
            {
                sweep.firstTouchShelf.BeginControl(FileOf(m));
                controlPending = true;
            }

            try
            {
                if (controlPending)
                {
                    await ControlFileReadAsync();
                }

                // The run is aborting before a fresh read's failure was vetted: nothing vouches for the kill and no cold
                // run will decide it, so it is left unscored rather than Killed once its path is named.
                freshUnvetted = FreshRead && !freshReadToCold && freshEnd != FreshReadEnd.Passed
                    && sweep.abort.IsCancellationRequested
                    && !(freshEnd == FreshReadEnd.NamedKill
                        && MutantDecision.KillStandsOnAbort(
                            replayPassed,
                            KillRecheckControlFails,
                            FileRead,
                            fileControlClean));
                if (FreshRead && !freshReadToCold && !freshUnvetted && res is { } freshRun
                    && (freshRun.Failed > 0 || freshRun.Cancelled))
                {
                    // A file read's kill rests on tests the covering key the history keeps it under doesn't hold: the
                    // killer, or a sibling that set up what the killer read. An edit to one would leave a reused kill
                    // standing, so the history records the kill without its test, and the next run reads it again.
                    if (FileRead)
                    {
                        sweep.UnnamedKills.TryAdd(m.Id, 0);
                    }

                    if (FirstTouchRead)
                    {
                        sweep.firstTouchShelf.RecordKill(FileOf(m));
                    }

                    Interlocked.Increment(ref FirstTouchRead ? ref sweep.Reads.FirstTouch.Kills
                        : ref UnreachedRecheck ? ref sweep.Reads.Unreached.Overturned : ref sweep.Reads.History.KillsOverturned);
                }
                else if (FirstTouchRead && !freshReadToCold && !freshUnvetted && freshEnd == FreshReadEnd.Passed)
                {
                    sweep.firstTouchShelf.RecordMiss(FileOf(m));
                }
            }
            finally
            {
                if (controlPending)
                {
                    sweep.firstTouchShelf.EndControl(FileOf(m));
                }
            }

            return true;
        }

        // The fresh read's killer, unless its clean replay vouched for it: whether it passes alone in a new worker
        // with no mutant active, which decides whether the kill stands or goes to a cold run.
        private async Task<bool> VetKillerAloneAsync(string killer)
        {
            if (!sweep.replayable.TryGetValue(killer, out var passesAlone))
            {
                if (!await MoveToFreshWorkerAsync("kill-recheck-control", runsMutant: false))
                {
                    return false;
                }

                var ok = await sweep.ReplaysCleanTwiceAsync(lane.Worker, killer, span);
                if (ok is { } vetted && sweep.replayable.TryAdd(killer, vetted) && !vetted)
                {
                    Interlocked.Increment(ref sweep.Reads.Replay.Unreplayable);
                }

                passesAlone = ok == true;
                // Those runs built what the test caches with no mutant active: the worker goes before the next
                // mutant finds it built.
                poisonedBy ??= killer;
            }

            killVouched = passesAlone;
            freshReadToCold = KillRecheckControlFails || !MutantDecision.KillRecheckStands(replayPassed, passesAlone);
            return true;
        }

        // A file read's tests aren't the suite's: one can fail after another whatever the mutant does, where a test
        // the read left out would have reset what the first left behind. Neither a clean replay nor the test
        // passing alone rules that out, so the file's tests also run once, in the read's order, in a worker of
        // their own with no mutant active. A failure there voids the read: the warm pass stands, unverified, as
        // it would without the read, rather than sending every mutant of the file to a cold run.
        private async Task ControlFileReadAsync()
        {
            var file = FileOf(m);
            var controlStart = Time.GetTimestamp();
            var clean = await sweep.fileSetClean.GetOrAdd(
                    file,
                    _ => new(() => sweep.FileRunsCleanAsync(survivor.FileTests!, span)))
                .Value;
            // The drift watch times the deciding run alone, as it does past a clean replay.
            lastRunAt += Time.GetTimestamp() - controlStart;
            span?.SetTag("first_touch_read_control", clean);
            fileControlClean = clean;
            if (!clean)
            {
                sweep.firstTouchShelf.RecordVoided(file);
                Interlocked.Increment(ref sweep.Reads.FirstTouch.Voided);
                (res, tests) = warmPass;
                path = path with { FileReadVoided = true };
                // The warm pass tested nothing, and a survivor is reused on sight: the next run reads it again.
                sweep.Doubts.Unread.TryAdd(m.Id, 0);
            }
        }

        private void TraceVerdict(MutantStatus verdict, string decision, int passed, int failed,
            bool requeued = false) =>
            RunTrace.WarmVerdict(span, verdict, decision, passed, failed, ReadMs, decidedBy, requeued);

        private FreshReads FreshReadFlags() =>
            new(freshReadToCold, survivor.UnreachedFirstFresh, unreachedFreshToCold, FirstTouchRead, UnreachedRecheck);

        private TimeSpan ReadTime => readTook ?? Time.GetElapsedTime(readBegan);

        private long ReadMs => (long)ReadTime.TotalMilliseconds;

        private bool BesideSpin() => sweep.BesideSpin(lane.Number, ReadTime);

        private async Task<AfterRead> SettleAsync()
        {
            readTook ??= Time.GetElapsedTime(readBegan);
            lastRunMs = (long)Time.GetElapsedTime(lastRunAt).TotalMilliseconds;
            // Which path decided this verdict, for the report's statusReason: a mutant
            // re-scored after a withdrawn timeout must say so, or a squeeze reads as a plain run.
            path = path with { Requeued = sweep.requeuedOnce.ContainsKey(m.Id) };
            decidedBy = path.Describe();
            if (survivor.FileTests is { } fileSet && !path.FileReadVoided)
            {
                sweep.Doubts.FileReads[m.Id] = fileSet;
            }
            else
            {
                sweep.Doubts.FileReads.TryRemove(m.Id, out _);
            }

            if (freshUnvetted)
            {
                sweep.ledger.Record(m.Id, MutantStatus.Pending, ReadMs);
                TraceVerdict(MutantStatus.Pending, "kill-recheck-aborted", 0, 0);
                return AfterRead.NextMutant;
            }

            if (res is not { } r)
            {
                return await SettleUnansweredAsync();
            }

            SettleAnswered(r);
            return AfterRead.CheckWorker;
        }

        // How a worker that returned no answer ended, and what that measures. Waits on its exit code.
        private HardKill MeasureHardKill()
        {
            var worker = lane.Worker;
            var exitCode = worker.ExitCodeWithin(WarmKills.CrashExitWaitMs);
            var ranMs = worker.ReportsProgress ? Math.Max(0, lastRunMs - lastRun.IdleMs) : lastRunMs;
            // A run killed with no test running is measured by nothing: it was stuck in the suite's
            // set-up or teardown, which no budget counts, so the history can't reuse it as a hang. One
            // killed in a test is measured by the time its tests ran, as the worker's budget is.
            var overrun = worker.ReportsProgress && lastRun.EndedIdle && exitCode is null
                ? 0
                : WarmKills.HardKillOverrun(exitCode, worker.ReportsProgress, ranMs, tests.TimeoutMs, tests.InactivityMs,
                    ExpectedMs, sweep.budget.TrySlowestMs(covering, out var slowestMs) ? slowestMs : null,
                    OverstayOverrun());
            // What a busy machine had to slow the run by to end it so: the overstaying test's own
            // margin when the worker named it, the run's otherwise.
            var margin = exitCode == WorkerExit.Overstay && lastRun.Overstayed is { } named
                && sweep.budget.TryOverstayOverrunOf(named, tests.TimeoutMs, out var own)
                ? own
                : overrun;
            // No RES at all: which of crash, silence or budget ended it, as the overrun reads it.
            return new HardKill(exitCode,
                WarmKills.HardKillCause(exitCode, worker.ReportsProgress, lastRun.EndedIdle, ranMs, tests.TimeoutMs, tests.InactivityMs,
                    WorkerRun.GraceMs), overrun, margin);
        }

        // A worker whose test runner refused to run stops the run: no reading of this mutant, or any other, can be
        // trusted.
        private async Task RefuseOnHostErrorAsync()
        {
            if (lane.Worker.ExitCodeWithin(WarmKills.CrashExitWaitMs) != WorkerExit.HostError)
            {
                return;
            }

            var stderr = await lane.Worker.StderrTailAsync();
            var reason = stderr?.Split('\n').Select(l => l.Trim())
                .FirstOrDefault(l => l.StartsWith(WorkerExit.HostErrorLine, StringComparison.Ordinal))?[WorkerExit.HostErrorLine.Length..];
            throw ExitException.Refused(WorkerExit.HostErrorRefusal(reason));
        }

        // Whether a server found its port taken on a thread of its own, which took the worker down with no test to
        // name, while other processes ran that could have had the port.
        private async Task<bool> CrashedOnPortAsync() =>
            Collisions.Enabled
            && sweep.sweepKind is SweepKind.Scoring or SweepKind.SharedFailureRecheck or SweepKind.UnstableTestRecheck
            && lane.Worker.ExitCodeWithin(WarmKills.CrashExitWaitMs) is { } code && code != WorkerExit.Overstay
            && Collisions.IsPort(await lane.Worker.StderrTailAsync());

        private async Task<AfterRead> SettleUnansweredAsync()
        {
            if (sweep.abort.IsCancellationRequested)
            {
                // The run is aborting — a terminal-delivered Ctrl-C SIGINTs the whole
                // process group, so the worker's death is the abort, not the mutant.
                // Leave it Pending (unscored), don't respawn.
                sweep.ledger.Record(m.Id, MutantStatus.Pending, ReadMs);
                span?.Stop();
                lane.Worker.Kill("abort");
                return AfterRead.EndLane;
            }

            await RefuseOnHostErrorAsync();
            if (leftOut == 0)
            {
                sweep.MarkDecidedFull(m.Id);
            }

            var unanswered = MutantDecision.SettleUnanswered(
                new UnansweredReading(sweep.sweepKind, priors.WarmFirst, FreshReadFlags(),
                    lane.Worker.ReportsProgress, lastRun.TestStarted, sweep.Runs.LanesMax > 1, decidedBy,
                    ReadMs),
                MeasureHardKill, BesideSpin);
            switch (unanswered.Kind)
            {
                case Settled.ToCold:
                    TraceVerdict(MutantStatus.Pending, unanswered.Trace, 0, 0);
                    sweep.Cold.Send(m, unanswered.Verdict.Millis, unanswered.Cold);
                    break;
                case Settled.Held:
                    sweep.ledger.Record(m.Id, unanswered.Verdict);
                    sweep.Doubts.HeldForAlone[m.Id] = new HeldKill(m, tests.EnvelopeCeiling, unanswered.NoTest, unanswered.Margin,
                        unanswered.HeldKill, Hard: true, unanswered.Spun, lastRun.Overstayed);
                    TraceVerdict(MutantStatus.Pending, unanswered.Trace, 0, 0);
                    break;
                case Settled.NoTestTwice:
                    sweep.ledger.Record(m.Id, unanswered.Verdict);
                    sweep.ReadAlone(m, confirmed: false);
                    TraceVerdict(MutantStatus.Pending, unanswered.Trace, 0, 0);
                    break;
                case Settled.HardKilled when await CrashedOnPortAsync():
                    // Its timeout counts are the recheck's, which decides it.
                    sweep.ledger.Record(m.Id, unanswered.Verdict);
                    sweep.Doubts.CollisionKills[m.Id] = new CollisionKill(m, [], SuiteFinished: false, PortCrash: true);
                    TraceVerdict(MutantStatus.Killed, unanswered.Trace, 0, 0);
                    break;
                default:
                    sweep.ledger.Record(m.Id, unanswered.Verdict);
                    if (sweep.sweepKind == SweepKind.AloneRescore)
                    {
                        Interlocked.Increment(
                            ref unanswered.Hung ? ref sweep.Runs.AloneHung : ref sweep.Runs.AloneCrashed);
                        sweep.ReadAlone(m, confirmed: true);
                    }

                    Interlocked.Increment(ref sweep.Runs.CrashKilled);
                    TraceVerdict(MutantStatus.Killed, unanswered.Trace, 0, 0);
                    sweep.HardKills.Add((m, tests.EnvelopeCeiling));
                    break;
            }

            if (!quietUi && unanswered.Kind != Settled.NoTestTwice)
            {
                sweep.ui.WarmFinished(lane.Number, m, unanswered.Verdict.Status, coopTimeout: false, hardKill: true,
                    guardKill: false);
            }

            return await lane.ReplaceWorkerAsync("hard-kill", midMutant: false)
                ? AfterRead.NextMutant
                : AfterRead.EndLane;
        }

        private void SettleAnswered(RunResult r)
        {
            Interlocked.Add(ref sweep.Runs.WarmMs, ReadMs);
            var settlement = MutantDecision.Settle(
                new WarmReading(r, tests.Count, sweep.sweepKind, priors.WarmFirst, FreshReadFlags(),
                    cleanReplayToCold, lane.Worker.ReportsProgress, lastRun.TestStarted,
                    sweep.requeuedOnce.ContainsKey(m.Id), sweep.Doubts.HeldForAlone.ContainsKey(m.Id), sweep.Runs.LanesMax > 1,
                    decidedBy, tests.TimeoutMs, ReadMs,
                    WarmKills.TimeoutOverrun(lastRunMs, tests.TimeoutMs, ExpectedMs, OverstayOverrun()), leftOut),
                BesideSpin);
            settled = settlement;
            if (leftOut == 0 && !settlement.Requeue)
            {
                sweep.MarkDecidedFull(m.Id);
            }
            if (settlement.Hung)
            {
                Interlocked.Increment(ref sweep.Runs.AloneHung);
            }

            if (settlement.CountsTimeout)
            {
                Interlocked.Increment(ref sweep.Runs.TimeoutKilled);
            }

            if (settlement.CountsGuardKill)
            {
                Interlocked.Increment(ref sweep.Runs.GuardKilled);
            }

            var status = settlement.Verdict.Status;
            switch (settlement.Kind)
            {
                case Settled.ToCold:
                    TraceVerdict(status, settlement.Trace, r.Passed, r.Failed);
                    sweep.Cold.Send(m, settlement.Verdict.Millis, settlement.Cold);
                    break;
                case Settled.Held:
                    sweep.ledger.Record(m.Id, settlement.Verdict);
                    sweep.Doubts.HeldForAlone[m.Id] = new HeldKill(m, tests.EnvelopeCeiling, NoTest: false, settlement.Margin, settlement.HeldKill,
                        Hard: false, settlement.Spun, r.KilledBy);
                    TraceVerdict(status, settlement.Trace, r.Passed, r.Failed);
                    break;
                default:
                    if (settlement.Kind == Settled.UnderRan)
                    {
                        Interlocked.Increment(ref sweep.Runs.UnderRanKilled);
                        if (sweep.sweepKind == SweepKind.AloneRescore)
                        {
                            Interlocked.Increment(ref sweep.Runs.AloneUnderRan);
                        }
                    }

                    sweep.ledger.Record(m.Id, settlement.Verdict);
                    TraceVerdict(status, settlement.Trace, r.Passed, r.Failed,
                        requeued: settlement.Kind == Settled.Scored && span is not null && r.Cancelled
                        && !sweep.requeuedOnce.ContainsKey(m.Id));
                    if (settlement.CollisionKill)
                    {
                        sweep.Doubts.CollisionKills[m.Id] = new CollisionKill(m,
                            r.KilledBy is { } uid ? [(uid, r.Collision!)] : [], SuiteFinished: false);
                    }

                    break;
            }

            if (!quietUi)
            {
                sweep.ui.WarmFinished(lane.Number, m, status, r.Cancelled && !freshReadToCold, hardKill: false,
                    guardKill: settlement.CountsGuardKill);
            }

            // Alone, the read confirmed the kill unless it survived or stayed unscored.
            if (sweep.sweepKind == SweepKind.AloneRescore)
            {
                sweep.ReadAlone(m, confirmed: status == MutantStatus.Killed);
            }
        }

        /// <summary>After an answered verdict: whether the worker it ended in runs the next mutant, or is replaced
        /// first. False when its replacement didn't start, and the lane ends.</summary>
        public async Task<bool> KeepOrRecycleWorkerAsync()
        {
            var r = res!.Value;
            if (ReferenceEquals(lane.Worker, sizedWorker))
            {
                ObserveMutant();
            }

            if (r.WorkerExiting)
            {
                return await lane.ReplaceWorkerAsync("overstay-after-kill", midMutant: false);
            }

            var held = sweep.MeasureLane(lane.Worker, lane.Number);
            if (r.Cancelled)
            {
                RequeueTimeoutOnce();
            }

            var recycle = WatchDrift(r);

            // A lane holding more than its share of the memory is replaced between mutants, as a drifting
            // one is, so a cold run beside it still fits.
            var overMemory = recycle == DriftVerdict.None && poisonedBy is null && sweep.LaneCeilingBytes > 0
                && held > sweep.LaneCeilingBytes;
            if (overMemory)
            {
                if (!sweep.auditPass && Interlocked.Exchange(ref sweep.memoryRecycleWarned, 1) == 0)
                {
                    sweep.ui.Note(
                        $"  ! lane {lane.Number}: worker recycled — it held {MemoryPlan.Gb(held!.Value)} after its last "
                        + $"mutant, over a lane's share of the memory ({MemoryPlan.Gb(sweep.LaneCeilingBytes)}). "
                        + "Between mutants, so scored verdicts stand.");
                }
            }

            // A voided first-touch read's worker ran the file's tests with the mutant active, tests that fail in that
            // order with none: it goes before the next mutant finds what they left.
            if (recycle == DriftVerdict.None && poisonedBy is null && !overMemory && !path.FileReadVoided)
            {
                return true;
            }

            // Loud on first fire only — one line per run, not per recycle. The trust
            // note and the counters carry the totals.
            if (recycle != DriftVerdict.None && !sweep.auditPass
                && Interlocked.Exchange(ref sweep.recycleWarned, 1) == 0)
            {
                sweep.ui.Note(recycle == DriftVerdict.SustainedDrift
                    ? $"  ! lane {lane.Number}: worker recycled — its reruns had drifted, getting steadily slower against what the coverage pass predicted. No budget was stretched; scored verdicts stand."
                    : $"  ! lane {lane.Number}: worker recycled — {DriftDetector.BurstK} consecutive mutants timed out in it, which is the worker's problem and not theirs. Each is re-scored once, outside that process.");
            }

            var why = recycle switch
            {
                DriftVerdict.SustainedDrift => "recycle-drift",
                DriftVerdict.TimeoutBurst => "recycle-burst",
                _ when overMemory => "recycle-memory",
                _ when poisonedBy is null && path.FileReadVoided => "first-touch-read-voided",
                _ => "clean-replay-poisoned",
            };
            if (poisonedBy is not null)
            {
                sweep.PromotePoisonedFile(FileOf(m));
            }

            // A test that passed there before is tried again while its replays keep failing: were the mutants poisoning
            // their workers it would pass every time.
            var vets = poisonedBy is { } vetting
                && (!sweep.replayable.TryGetValue(vetting, out var speaks) || (speaks && sweep.Unmutated.TryAgain(
                    vetting)));
            if (!await lane.ReplaceWorkerAsync(why, midMutant: false, ownFolder: vets))
            {
                // No worker to ask in, most often since this was the lane's last mutant.
                if (vets)
                {
                    sweep.Unmutated.LeaveUnasked(poisonedBy!);
                }

                return false;
            }

            if (vets && poisonedBy is { } vet)
            {
                // The replacement worker has run nothing yet: the test's two runs there say whether its replay
                // can speak for a worker at all. When both pass, keep the worker for regular warm reads (marking
                // it non-fresh so fresh-preferring items wait for an untouched worker) instead of respawning again.
                var ok = await sweep.ReplaysCleanTwiceAsync(lane.Worker, vet, span);
                if (ok is false && (sweep.replayable.TryAdd(vet, false) || sweep.replayable.TryUpdate(vet, false, true)))
                {
                    Interlocked.Increment(ref sweep.Reads.Replay.Unreplayable);
                }
                else if (ok is true)
                {
                    sweep.replayable.TryAdd(vet, true);
                    lane.LastSized = lane.Worker;
                    return true;
                }

                return await lane.ReplaceWorkerAsync("clean-replay-vet", midMutant: false);
            }

            return true;
        }

        // Requeue-once, UNCONDITIONALLY. Split from recycle because the
        // two treat different diseases: drift belongs to a WORKER and recycling
        // cures it, while a contention squeeze — budgets sized on a quiet machine
        // and spent on a busy one — belongs to the MACHINE, and recycling there
        // spends more of the resource that is already short. Requeue is the only
        // remedy that reaches contention we did not create (a shared CI runner),
        // where no internal gate can help. Placement at the TAIL is the work: it
        // moves the mutant past the window the squeeze occupied.
        //
        // ONCE, so a genuine hang costs one confirmation rerun and never a loop —
        // it re-times-out wherever it lands next and keeps its Killed. Which timeouts
        // are requeued is the decision's (Settlement.Requeue).
        private void RequeueTimeoutOnce()
        {
            if (!settled!.Requeue || !sweep.requeuedOnce.TryAdd(m.Id, 0))
            {
                return;
            }

            Interlocked.Increment(ref sweep.Runs.TimeoutRequeues);
            // The requeue WITHDRAWS this mutant's timeout verdict, so the timeout it
            // was counted for when it settled goes with it — the rerun
            // re-counts it if it times out again. Without this the summary's
            // "(N by timeout)" double-counts every requeued hang, and on a squeeze it
            // attributes a timeout to a mutant that ends up Survived. The UI tallies
            // already unwind in WarmRequeued.
            Interlocked.Decrement(ref sweep.Runs.TimeoutKilled);
            // And the VERDICT goes with the counter. Withdrawing it from the counters
            // alone would leave the ledger holding a Killed nobody stands behind: if
            // the rerun never happens — Ctrl-C drains the queue, or a burst recycle
            // cannot spawn the replacement lane — the report would score that
            // withdrawn reading rather than leaving the mutant unscored. Pending is
            // the honest state, and it is outside the score's denominator. Recorded
            // BEFORE the enqueue, so the only writer that can follow it is the rerun.
            sweep.ledger.Record(m.Id, MutantStatus.Pending, ReadMs);
            if (!quietUi)
            {
                sweep.ui.WarmRequeued(lane.Number, m);
                if (Interlocked.Exchange(ref sweep.requeueWarned, 1) == 0)
                {
                    sweep.ui.Note(
                        $"  ! lane {lane.Number}: mutant #{m.Id} timed out and is re-scored once later in the sweep — a budget spent under contention looks exactly like a hang, and only the second reading tells them apart. No budget was moved.");
                }
            }

            requeueQueue.Enqueue(new QueuedMutant(m, attempt + 1));
        }

        // The drift watch. Budgets never move, so this
        // is what NOTICES: a worker whose reruns are quietly GROWING away from the
        // coverage pass's timings is retired before it starts squeezing the mutants
        // behind it. Growth, not height: a flat multiplier is contention, which belongs to
        // the machine and which recycling only makes worse.
        private DriftVerdict WatchDrift(RunResult r)
        {
            if (r.Cancelled)
            {
                // The burst rule keeps RECYCLE and nothing else. Consecutive timeouts on
                // distinct mutants with nothing completing between are the worker's problem,
                // not theirs — the drift signature in the regime where the budget ceiling
                // sits too close to healthy cost for a completed run to reveal it first.
                if (lane.Drift.CoopTimeout(m.Id))
                {
                    Interlocked.Increment(ref sweep.Runs.BurstRecycles);
                    return DriftVerdict.TimeoutBurst;
                }

                return DriftVerdict.None;
            }

            if (r.UnderRan(tests.Count) || r.IsGuardKill)
            {
                // A guard kill ran until the watchdog fired its deadline, so its elapsed is the
                // watchdog's, not the worker's pace, and far above its prediction. Read
                // as a rerun, a few in one window would recycle healthy workers.
                lane.Drift.CompletedUnmeasurable();
                return DriftVerdict.None;
            }

            if (lane.Drift.Completed(lastRunMs,
                    sweep.budget.TryPredictedMs(ran.Uids, out var predicted) ? predicted : null))
            {
                Interlocked.Increment(ref sweep.Runs.DriftRecycles);
                return DriftVerdict.SustainedDrift;
            }

            return DriftVerdict.None;
        }
    }
}
