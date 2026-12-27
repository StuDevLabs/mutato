using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Mutato.Cli.Coverage;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Tracing;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Sweep;

// The warm phase: coverage-filtered mutants sharded across N worker lanes.
// A mutant that hangs (a delay or wait that BLOCKS rather than spins, which the
// loop guard can't catch) is a TIMEOUT
// KILL. The budget is ADAPTIVE per mutant: k × the baseline runtime of its
// covering tests, floored/ceilinged — so a mutant covered by fast tests is
// killed in ~2s while a genuinely slow one gets headroom (no false timeouts).
// The worker cancels cooperatively at that budget (no respawn where the test
// honours cancellation); only truly-stuck native waits hit the orchestrator's
// outer deadline and get hard-killed + respawned.
internal sealed partial class WarmSweep
{
    /// <summary>Whether a sweep reads each mutant in a worker no other mutant ran in: the rechecks that re-decide a
    /// reading, and have no clean replay or unreached re-read of their own to catch what an earlier mutant left
    /// cached.</summary>
    public static bool FreshWorkerEach(SweepKind kind) =>
        kind is SweepKind.SharedFailureRecheck or SweepKind.AloneRescore or SweepKind.UnstableTestRecheck;

    /// <summary>Set, this sweep reads each mutant in a fresh worker whatever its kind: what an earlier one left
    /// behind, such as an open port, would decide the next.</summary>
    public bool FreshWorkers
    {
        get; init;
    }

    private bool FreshEach => FreshWorkers || FreshWorkerEach(sweepKind);

    // How long a killed worker gets to exit before the next one starts, where it has to run alone.
    private const int AloneExitWaitMs = 10_000;

    // Outer read deadline = the budget the worker is already honouring + this grace.
    private const int ResGraceMs = 1500;

    private string SweepTag => sweepKind switch
    {
        SweepKind.Audit => SweepTags.Audit,
        SweepKind.CollisionRecheck => SweepTags.Snapshot,
        SweepKind.SharedFailureRecheck => SweepTags.SharedFailure,
        SweepKind.AloneRescore => SweepTags.Alone,
        SweepKind.UnstableTestRecheck => SweepTags.UnstableTest,
        _ => SweepTags.Scoring
    };

    /// <summary>The phase this sweep's work is traced under. Set before each run of it, because a
    /// sweep's collision recheck happens in a later phase than its scoring.</summary>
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
    // The survivors that run only the covering tests they haven't survived yet, which covTests holds; widened holds
    // the full covering tests scheduled for subsequent readings, while decidedFull tracks mutants actually settled by
    // a full-covering-test reading (kept separate so widening mid-sweep does not hide an already-settled or in-flight
    // narrowed survivor from reconciliation).
    private readonly IReadOnlyDictionary<int, string[]> narrowed;
    private readonly ConcurrentDictionary<int, string[]> widened = new();
    private readonly ConcurrentDictionary<int, byte> decidedFull = new();
    private readonly Func<Mutant, string[]> allCovering;
    // The classes of a mutant's covering tests, as --exclude-test-class takes them.
    private readonly Func<Mutant, IEnumerable<string>> classesOf;
    // The per-mutant budget arithmetic (adaptive/inactivity/envelope), extracted so it is
    // unit-testable without a sweep — see SweepBudget.
    private readonly SweepBudget budget;

    private readonly record struct QueuedMutant(Mutant Mutant, int Attempt);

    private readonly LaneQueue<QueuedMutant> queue;
    // Mutants an overlapped recheck may still route another way, kept out of the queue until it lands: read before,
    // their verdict would depend on how fast the pass was.
    private readonly List<Mutant> waiting;
    // Completes once `waiting` is in the queue.
    private Task routesKnown = Task.CompletedTask;

    // Nothing in the queue, and nothing still to come into it. In this order: the mutants go in before the task ends.
    private bool NothingLeft => routesKnown.IsCompleted && queue.IsEmpty;

    private readonly CancellationToken abort;
    // Mutants also hit outside any test, and where the ones that get through their named
    // tests go next. Empty for a sweep with nothing to confirm, and for the audit.
    private readonly IReadOnlySet<int> confirmCold;
    private readonly ChannelWriter<Mutant>? coldQueue;
    // Mutants hit off their test's flow, attributed to the running test: decided warm, but a kill
    // repeats in a fresh worker as a warm-first one does.
    private readonly IReadOnlySet<int> rereadKills;
    // The warm-first mutants there for a hit under a type initializer alone. Only their survivors owe the cold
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
    // Known killers that failed alone with no mutant active, by the uids tried: never evidence.
    // Lazy, because GetOrAdd can run its factory more than once for one key, and each run starts a worker.
    private readonly ConcurrentDictionary<string, Lazy<Task<bool?>>> passesAlone = new(StringComparer.Ordinal);
    // The cold probe's tally: the tests that have killed mutants of each declaring type this run, and how often.
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, int>> killersByType =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> caseMs;
    // The coverage pass's tests that skip themselves at run time: each RUN marks them, and a run's skips
    // count as having run for those alone.
    private readonly CoverageData baseline;
    private readonly IReadOnlyDictionary<int, string[]> knownKillers;
    // Kills the history saw before on the same known test: no second reading when this run's repeats it.
    private readonly IReadOnlySet<int> trustedKills;
    // Warm mutants the history saw survive last run: a kill now is read again in a fresh worker.
    private readonly IReadOnlySet<int> survivedLastRun;
    // Warm mutants the history saw killed under the same code and tests: a survivor now is read again in a
    // fresh worker, where no earlier mutant has filled a cache the mutant would build.
    private readonly IReadOnlySet<int> killedLastRun;

    /// <summary>The unreached recheck is on unless MUTATO_UNREACHED_RECHECK=0.</summary>
    public static readonly bool UnreachedRecheckOn = EnvKnobs.UnreachedRecheck.Value != "0";

    /// <summary>The first-touch read is on unless MUTATO_FIRST_TOUCH_READ=0.</summary>
    public static readonly bool FirstTouchReadOn = EnvKnobs.FirstTouchRead.Value != "0";

    // The first-touch read's tests: every test covering a warm mutant in the same source file. A first-touch
    // mutant's own covering tests are whichever filled the cache first, often one test, and seldom the one
    // that would see it; its file's tests mostly hold that one.
    private readonly ILookup<string, Mutant> warmByFile;
    private readonly ConcurrentDictionary<string, string[]> fileTests = new(StringComparer.Ordinal);

    // Whether each file's read tests pass in their order in a worker of their own with no mutant active, run once
    // per file the first time a read's kill needs it.
    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> fileSetClean = new(StringComparer.Ordinal);

    // Per-file tally for first-touch reads: shelves further reads for a file once its earlier ones yielded no kills.
    private readonly FirstTouchShelf firstTouchShelf = new();

    /// <summary>Kills a first-touch read decided: they rest on the file's tests, which the covering key doesn't
    /// hold, so the history records them with no killer and they are never reused.</summary>
    public readonly ConcurrentDictionary<int, byte> UnnamedKills = new();

    private async Task<bool> FileRunsCleanAsync(string[] uids, Activity? span)
    {
        var (started, result) = await RunFreshAsync(0, uids, "first-touch-read-control", span);
        return started && result is { Failed: 0, Cancelled: false } r && !r.UnderRan(uids.Length);
    }

    private static string FileOf(Mutant m) => m.Source?.File ?? m.DeclaringType;

    // Each sibling's tests fastest first before the union is, as measured: the sort is stable, so tests of
    // equal time keep that order, and an order-dependent suite kills by it.
    private string[] FileTests(Mutant m) => fileTests.GetOrAdd(FileOf(m), f => warmByFile[f]
        .SelectMany(o => baseline.Map[o.Id].Where(u => u != CoverageMap.Sentinel)
            .OrderBy(u => caseMs.GetValueOrDefault(u)))
        .Distinct(StringComparer.Ordinal)
        .OrderBy(u => caseMs.GetValueOrDefault(u))
        .ToArray());

    /// <summary>The mutants a fresh read sent on to a cold full-suite run: the history records them as cold,
    /// since the whole suite decided them.</summary>
    public readonly ConcurrentDictionary<int, byte> KillRecheckCold = new();

    /// <summary>MUTATO_KILL_RECHECK_CONTROL=fail takes every fresh read's kill as unvouched for, so it goes on to a
    /// cold run: for fixtures, whose tests can't fail alone on cue; never a real run's setting.</summary>
    private static readonly bool KillRecheckControlFails =
        EnvKnobs.KillRecheckControl.Value == "fail";
    // Clean replay: a warm kill's failing test runs again in the same worker with no mutant active. On a
    // first reading, a failure there means the worker fails it whatever the mutant does (an earlier mutant built a
    // cached object, a leaked thread wrote to the console), so the worker is replaced and the mutant re-decided in a
    // fresh one. On a kill already decided in a fresh worker, it means the mutant left the worker failing its own
    // killer: the verdict stands and the worker is replaced before the next mutant inherits it.
    // MUTATO_CLEAN_REPLAY=0 turns it off.
    public static readonly bool CleanReplayOn = EnvKnobs.CleanReplay.Value != "0";
    /// <summary>The mutants <see cref="FreshReadStats.CleanReplays.ToCold"/> counts: the whole suite decides them, so the cold
    /// phase tries no test of theirs alone first.</summary>
    public readonly ConcurrentDictionary<int, byte> CleanReplayCold = new();
    /// <summary>Whether a test's replay can speak for a worker: checked once, the first time a replay fails after a
    /// kill decided in a fresh worker, by running the test twice alone in the replacement worker with no mutant
    /// active. A test that fails there (it needs a sibling's setup, or fails on a second run in one process) would
    /// otherwise cost every kill it scores two fresh workers, so its kills are not replayed.</summary>
    private readonly ConcurrentDictionary<string, bool> replayable = new(StringComparer.Ordinal);
    // Kills the history saw before on the same known test, under the same rules as trustedKills but for every warm
    // mutant: a repeat of one needs no replay.
    private readonly IReadOnlySet<int> replayTrusted;
    /// <summary>Mutants whose known killer didn't kill alone, for the history to stop trying.</summary>
    public readonly ConcurrentDictionary<int, byte> KnownKillerMissed = new();
    /// <summary>Survivors the unreached recheck or the first-touch read would have read again but didn't
    /// settle: it was off, shelved for that file, the run aborted first, or the read was voided. The history leaves
    /// them unrecorded, so a later run reads them rather than reusing a verdict that tested nothing.</summary>
    public readonly ConcurrentDictionary<int, byte> Unread = new();

    /// <summary>How the runs went, frozen into a <see cref="SweepStats"/> by <see cref="Stats"/>.</summary>
    public WarmRunStats Runs;

    /// <summary>The readings made in a fresh worker beyond a mutant's first, by what sent it there.</summary>
    public FreshReadStats Reads;

    // Lanes that have started a worker; with lanesBetweenWorkers, what Lanes reads.
    private int lanesStarted;

    /// <summary>What a lane may hold after a mutant before it is replaced (<see cref="MemoryPlan.LaneCeilingBytes"/>);
    /// 0 for no ceiling.</summary>
    public long LaneCeilingBytes;

    private int memoryRecycleWarned;
    // The watch for a failure repeated word for word (Reads.Redecided.Shared). SharedSuspects: kills taken as read
    // whose failure turned out suspect, for the recheck.
    private readonly SharedFailures<Mutant> sharedFailures = new();

    /// <summary>Whether this sweep checks repeated failures (<see cref="SharedFailureRecheck.OnFor"/>); set for the
    /// scoring sweep from the host its workers run.</summary>
    public bool SharedFailuresOn
    {
        get; init;
    }

    // The mutants this sweep has already claimed for a warm lane (1), rerouted cold by a late recheck (2), or
    // settled in a warm lane so a late recheck can enqueue them cold immediately (3).
    private const int ClaimWarm = 1;
    private const int ClaimCold = 2;
    private const int ClaimWarmDone = 3;
    private readonly ConcurrentDictionary<int, int> mutantClaim = new();
    // Deduplicates mutants promoted into the fresh-preferring queue while their original entry remains in queue.
    // Keyed by (mutantId, attempt) so a timeout requeue (attempt + 1) at the tail cannot be started early by a stale
    // attempt-0 entry still sitting ahead in the main queue.
    private readonly ConcurrentDictionary<(int MutantId, int Attempt), byte> startedMutants = new();
    private readonly ConcurrentDictionary<int, byte> promotedFresh = new();
    private readonly ConcurrentDictionary<string, byte> poisonedFiles = new(StringComparer.Ordinal);
    private readonly HashSet<int> waitingIds = new();

    /// <summary>Mutants this sweep deferred to the cold phase (warm-first, unreached, first-touch read, clean replay,
    /// or kill recheck).</summary>
    public readonly ConcurrentDictionary<int, ColdReason> SentToCold = new();

    /// <summary>Mutants an overlapped recheck claimed and queued cold mid-sweep before any warm lane started them.
    /// </summary>
    public readonly ConcurrentDictionary<int, byte> QueuedByRecheck = new();

    /// <summary>Mutants an overlapped recheck rerouted cold (mid-sweep or after warm drain), so post-sweep warm
    /// rechecks leave them to their cold run.</summary>
    public readonly ConcurrentDictionary<int, byte> ReroutedCold = new();

    /// <summary>Mutants whose warm read already saw them in <see cref="FirstTouchLeftWarm"/>.</summary>
    public readonly ConcurrentDictionary<int, byte> FirstTouchReadAttempted = new();

    private volatile IReadOnlySet<int> firstTouchLeftWarm = new HashSet<int>();

    /// <summary>The first-touch mutants the scan left in a warm lane over its reroute budget, which the
    /// unreached recheck leaves to the first-touch read; set for the scoring sweep.</summary>
    public IReadOnlySet<int> FirstTouchLeftWarm
    {
        get => firstTouchLeftWarm;
        init => firstTouchLeftWarm = value;
    }

    /// <summary>Updates <see cref="FirstTouchLeftWarm"/> once an overlapped recheck completes.</summary>
    public void SetFirstTouchLeftWarm(IReadOnlySet<int> leftWarm) => firstTouchLeftWarm = leftWarm;

    // Warm mutants in this sweep by id, for mid-sweep widening if an overlapped recheck finds the suite non-idempotent.
    private readonly Dictionary<int, Mutant> warmById;

    // Guards mid-sweep recheck notifications against running concurrently with or after the sweep closes coldQueue.
    private readonly Lock recheckNotifyLock = new();
    private bool recheckNotifyClosed;

    /// <summary>Stops mid-sweep recheck notifications before <c>coldQueue</c> is completed, waiting for any in-flight
    /// <see cref="NotifyRecheck"/> call to finish.</summary>
    public void CloseRecheckNotifications()
    {
        lock (recheckNotifyLock)
        {
            recheckNotifyClosed = true;
        }
    }

    /// <summary>Applies an overlapped recheck's findings while the warm sweep is still running: skips untaken
    /// first-touch mutants and sends them straight to the cold queue, arms <see cref="FirstTouchLeftWarm"/> for
    /// remaining warm reads, and widens narrowed survivors if the suite is not idempotent.</summary>
    public void NotifyRecheck(IReadOnlyList<Mutant> reroutedCold, IReadOnlySet<int> leftWarm, bool failedIdempotence)
    {
        lock (recheckNotifyLock)
        {
            if (recheckNotifyClosed)
            {
                return;
            }
            firstTouchLeftWarm = leftWarm;
            if (failedIdempotence && narrowed.Count > 0)
            {
                foreach (var id in narrowed.Keys)
                {
                    if (warmById.TryGetValue(id, out var m))
                    {
                        Widen(m);
                    }
                }
            }
            foreach (var m in reroutedCold)
            {
                ReroutedCold.TryAdd(m.Id, 0);
                if (!abort.IsCancellationRequested && coldQueue is not null && covTests.ContainsKey(m.Id))
                {
                    var claimedCold = mutantClaim.TryAdd(m.Id, ClaimCold);
                    var alreadyDone = !claimedCold && mutantClaim.TryGetValue(m.Id, out var st)
                        && st == ClaimWarmDone && !SentToCold.ContainsKey(m.Id);
                    if ((claimedCold || alreadyDone) && QueuedByRecheck.TryAdd(m.Id, 0))
                    {
                        if (alreadyDone)
                        {
                            HeldForAlone.TryRemove(m.Id, out _);
                            CollisionKills.TryRemove(m.Id, out _);
                            Unread.TryRemove(m.Id, out _);
                            ledger.Record(m.Id, MutantStatus.Pending);
                        }
                        if (!auditPass)
                        {
                            ui.ColdQueued(m);
                        }
                        coldQueue.TryWrite(m);
                    }
                }
            }
        }
    }

    /// <summary>Claims <paramref name="mutantId"/> for a warm lane unless an overlapped recheck already routed it
    /// straight to the cold queue.</summary>
    internal bool ClaimForWarm(int mutantId) => mutantClaim.GetOrAdd(mutantId, ClaimWarm) != ClaimCold;

    /// <summary>Marks <paramref name="m"/>'s warm read complete so a late overlapped recheck can enqueue it cold
    /// immediately rather than waiting until the warm sweep drains; if the recheck already flagged it, enqueues it
    /// now.</summary>
    internal void MarkWarmFinished(Mutant m)
    {
        lock (recheckNotifyLock)
        {
            mutantClaim[m.Id] = ClaimWarmDone;
            if (!recheckNotifyClosed && !abort.IsCancellationRequested && coldQueue is not null
                && ReroutedCold.ContainsKey(m.Id) && !SentToCold.ContainsKey(m.Id)
                && QueuedByRecheck.TryAdd(m.Id, 0))
            {
                HeldForAlone.TryRemove(m.Id, out _);
                CollisionKills.TryRemove(m.Id, out _);
                Unread.TryRemove(m.Id, out _);
                ledger.Record(m.Id, MutantStatus.Pending);
                if (!auditPass)
                {
                    ui.ColdQueued(m);
                }
                coldQueue.TryWrite(m);
            }
        }
    }
    public readonly ConcurrentBag<Mutant> SharedSuspects = new();
    private int recycleWarned, requeueWarned, carriedWarned;
    // Requeue-ONCE bookkeeping, sweep-wide rather than per worker: a mutant that coop-times
    // out gets exactly one confirmation rerun, wherever it lands next.
    private readonly ConcurrentDictionary<int, byte> requeuedOnce = new();
    /// <summary>Kills whose failure named a snapshot file or a port in use: provisional until decided alone.</summary>
    /// <summary>By mutant id: one entry each, so a later sweep's reading of a mutant (the shared-failure recheck)
    /// replaces its earlier one.</summary>
    public readonly ConcurrentDictionary<int, CollisionKill> CollisionKills = new();

    /// <summary>Collision kills the shared-failure recheck withdrew, kept for what they saw: which tests wrote
    /// which files, for the snapshot survivors' recheck. No longer kills to re-decide.</summary>
    public readonly ConcurrentBag<CollisionKill> CollisionWithdrawn = new();
    public readonly ConcurrentBag<(Mutant m, int ceiling)> HardKills = new();

    /// <summary>Timeout kills this sweep held back as no verdict, by mutant id, for a reading alone once the sweep is
    /// over (<see cref="AloneRescore"/>).</summary>
    public readonly ConcurrentDictionary<int, HeldKill> HeldForAlone = new();

    /// <summary>The lanes whose worker spun the CPU, and when: set on the scoring sweep, which samples each
    /// lane's worker while it runs. Null: not watched.</summary>
    public SpinWatch? Spin
    {
        get; init;
    }

    /// <summary>Mutants the alone re-score reads whatever the streak: their kill came beside another lane's spin,
    /// so hanging again doesn't count towards <see cref="AloneRescore.StreakToStop"/>.</summary>
    public IReadOnlySet<int> StreakExempt
    {
        get; init;
    } = new HashSet<int>();

    // The worker each lane last ran in, for the spin watch, and the sweep's own clock it samples on.
    private readonly ConcurrentDictionary<int, Worker> laneWorkers = new();
    private readonly long sweepBegan;
    private int spinWarned;

    // The alone re-score's run of reads that confirmed their kill, and whether it reached AloneRescore.StreakToStop:
    // the lane then takes no more mutants, and those left are unconfirmed.
    private readonly AloneStreak aloneStreak = new();

    /// <summary>The mutants the alone re-score took from its queue but never ran, for want of a fresh worker.
    /// </summary>
    public readonly ConcurrentDictionary<int, byte> AloneNotStarted = new();
    private volatile bool stopAlone;

    /// <summary>Whether the alone re-score stopped on <see cref="AloneRescore.StreakToStop"/> confirmed kills in a
    /// row, rather than for want of a worker.</summary>
    public bool StoppedOnHangs => stopAlone;

    /// <summary>The mutants this sweep never took from its queue: what the alone re-score left once it stopped.</summary>
    public IReadOnlyCollection<Mutant> Untaken => queue.Untaken.Select(q => q.Mutant).ToList();

    /// <summary>How the alone re-score of <see cref="HeldForAlone"/> came out.</summary>
    public AloneRescoreTally AloneTally;

    /// <summary>What became of the kills that rested on a test that also fails with no mutant active.</summary>
    public UnstableTally UnstableTally = UnstableTally.None;

    /// <summary>The approved snapshot files that changed while the run was on.</summary>
    public IReadOnlyList<string> ChangedSnapshots = [];

    /// <summary>How the tests whose clean replay failed did alone, in workers no mutant had run in.</summary>
    public readonly UnmutatedRuns Unmutated = new();

    /// <summary>Every warm run of the sweep so far was hard-killed with no test running.</summary>
    public bool Systemic => Runs.Systemic;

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
            Interlocked.Increment(ref Runs.CrashKilled);
            HardKills.Add((h.M, h.Envelope));
        }
        else if (k.Inferred)
        {
            Interlocked.Increment(ref Runs.TimeoutKilled);
        }
        else if (k.DeadlineEnded)
        {
            Interlocked.Increment(ref Runs.GuardKilled);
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
        Interlocked.Add(ref Runs.CrashKilled, recheck.Runs.CrashKilled);
        Interlocked.Add(ref Runs.TimeoutKilled, recheck.Runs.TimeoutKilled);
        Interlocked.Add(ref Runs.GuardKilled, recheck.Runs.GuardKilled);
        Interlocked.Add(ref Runs.RunsAnswered, recheck.Runs.RunsAnswered);
        Interlocked.Add(ref Runs.SetupHardKills, recheck.Runs.SetupHardKills);
        Interlocked.Add(ref Runs.TestHardKills, recheck.Runs.TestHardKills);
    }
    public readonly ConcurrentDictionary<int, int> BudgetOf = new(); // mutant id -> adaptive budget used (ms)

    /// <summary>The prediction's per-test dispatch term, for the run's own report of it.</summary>
    public double PerTestMs => budget.PerTestMs;
    public IReadOnlyList<(string Uid, double Ms)> OverCeiling => budget.OverCeiling();

    /// <summary>Each mutant this sweep runs and its predicted cost, for the progress line's time left.
    /// </summary>
    public IReadOnlyDictionary<int, double> PredictedCosts() =>
        covTests.ToDictionary(kv => kv.Key, kv => budget.PredictedMs(kv.Value));

    /// <summary>This sweep's test classes by their share of its predicted time, largest first.</summary>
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
        IReadOnlySet<int>? typeInitFirst = null,
        IReadOnlyDictionary<int, string[]>? narrowed = null,
        IReadOnlySet<int>? awaitRecheck = null)
    {
        this.narrowed = narrowed ?? new Dictionary<int, string[]>();
        this.killedLastRun = killedLastRun ?? new HashSet<int>();
        this.typeInitFirst = typeInitFirst ?? new HashSet<int>();
        this.survivedLastRun = survivedLastRun ?? new HashSet<int>();
        this.replayTrusted = replayTrusted ?? new HashSet<int>();
        this.knownKillers = knownKillers ?? new Dictionary<int, string[]>();
        this.trustedKills = trustedKills ?? new HashSet<int>();
        this.pool = pool;
        sweepBegan = pool.Time.GetTimestamp();
        this.ui = ui;
        this.abort = abort;
        this.ledger = ledger;
        sweepKind = kind;
        auditPass = kind != SweepKind.Scoring;
        this.confirmCold = confirmCold?.Ids ?? new HashSet<int>();
        coldQueue = confirmCold?.Queue;
        this.rereadKills = rereadKills ?? new HashSet<int>();
        budget = new SweepBudget(coverage.CaseMs, coverage.CaseEnvelope, timeoutSec, suiteWallMs, coverage.SetUp);
        caseMs = coverage.CaseMs;
        baseline = coverage;
        allCovering = m => Ordered(m, coverage.Map[m.Id]);
        warmById = warmCovered.ToDictionary(m => m.Id);
        covTests = warmCovered.ToDictionary(m => m.Id,
            m => this.narrowed.TryGetValue(m.Id, out var left) ? Ordered(m, left) : allCovering(m));
        classesOf = m => CoveringOf(m).Select(u => WarmTimeShare.ClassOf(u, coverage)).OfType<string>()
            .Distinct(StringComparer.Ordinal);
        warmByFile = (fileSiblings ?? warmCovered).ToLookup(FileOf, StringComparer.Ordinal);
        // LPT order: longest-budget (hang-prone, slow-suite) mutants first, so their waits
        // overlap the fast body across the pool instead of trailing into an idle drain.
        // In the scoring sweep, mutants whose kill would otherwise require a fresh-worker re-read
        // (warm-first, off-flow, last-run survivors) sit in the fresh-preferring queue so any
        // already-fresh worker takes them first without an extra respawn.
        // The audit pass inverts it — SPT — for one reason: it must not reproduce the
        // first pass's lane composition, or it would re-derive the same contaminated verdicts
        // and report a clean bill of health. Inverting guarantees a different mutant reaches
        // each type first in each lane, which is exactly the variable under test. It costs
        // the LPT drain-tail optimisation, which the audit (a fraction of the catalog, run
        // while the cold phase is still going) can afford.
        // The alone re-score keeps its caller's order, most doubtful first, since it may stop part way.
        IEnumerable<Mutant> ordered = kind switch
        {
            SweepKind.AloneRescore => warmCovered,
            SweepKind.Audit => warmCovered.OrderBy(m => budget.AdaptiveMs(covTests[m.Id])),
            _ => warmCovered.OrderByDescending(m => budget.AdaptiveMs(covTests[m.Id])),
        };
        var held = ordered.ToLookup(m => awaitRecheck?.Contains(m.Id) == true);
        waiting = [.. held[true]];
        foreach (var w in waiting)
        {
            waitingIds.Add(w.Id);
        }
        if (kind == SweepKind.Scoring)
        {
            var byFresh = held[false].ToLookup(m => PrefersFreshWorker(m.Id));
            queue = new LaneQueue<QueuedMutant>(
                byFresh[false].Select(m => new QueuedMutant(m, 0)),
                byFresh[true].Select(m => new QueuedMutant(m, 0)));
        }
        else
        {
            queue = new LaneQueue<QueuedMutant>(held[false].Select(m => new QueuedMutant(m, 0)));
        }

        // "*" names no test, so a warm-first mutant runs its named tests alone. The test that killed
        // the mutant last run goes first: bail then stops on it, where fastest-first would
        // pay for every cheaper test ahead of it.
        string[] Ordered(Mutant m, string[] uids)
        {
            var first = knownKillers?.GetValueOrDefault(m.Id) ?? [];
            return uids
                .Where(u => u != CoverageMap.Sentinel)
                .OrderBy(u => Array.IndexOf(first, u) is var i && i >= 0 ? i : int.MaxValue)
                .ThenBy(u => coverage.CaseMs.GetValueOrDefault(u))
                .ToArray();
        }
    }

    /// <summary>The tests a lane runs <paramref name="m"/> against: those covering it, or for a narrowed survivor the
    /// ones it hasn't survived yet, until <see cref="Widen"/>.</summary>
    internal string[] CoveringOf(Mutant m) => widened.GetValueOrDefault(m.Id) ?? covTests[m.Id];

    /// <summary>Whether a lane runs only some of the tests covering <paramref name="m"/>.</summary>
    internal bool RunsNarrowed(Mutant m) => narrowed.ContainsKey(m.Id) && !widened.ContainsKey(m.Id);

    private void Widen(Mutant m) => widened.TryAdd(m.Id, allCovering(m));

    /// <summary>Records that <paramref name="mutantId"/> was settled by a reading over all of its covering tests.
    /// </summary>
    internal void MarkDecidedFull(int mutantId) => decidedFull.TryAdd(mutantId, 0);

    /// <summary>The narrowed mutants that have not yet been decided by a full-covering-test reading: retained until a
    /// full reading settles them, even if <see cref="Widen"/> already scheduled full tests for later readings.
    /// </summary>
    public HashSet<int> DecidedNarrowed() => narrowed.Keys.Where(id => !decidedFull.ContainsKey(id)).ToHashSet();

    /// <summary>Runs each named test by itself under its mutant. Tests that collide on one thing run
    /// one after another, so nothing here can collide. <paramref name="freshWorkers"/> makes the mutant
    /// the first thing to touch its code, from before the suite is discovered. Each lane holds one worker at most, so this never has more
    /// test processes alive than the sweep did.</summary>
    public async Task<AloneResults> RunAloneAsync(IReadOnlyList<CollisionKill> kills, int lanes, bool freshWorkers,
        CancellationToken abort)
    {
        var results = new AloneResults();
        var groups = new ConcurrentQueue<List<(Mutant M, string Uid)>>(GroupByCollision(kills));
        await Task.WhenAll(Enumerable.Range(0, lanes).Select(async lane =>
        {
            Worker? worker = null;
            // Set once a worker outlived its kill: it may still have a port, so no later failure here is certain.
            var lingering = false;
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
                            StringComparison.Ordinal) != true
                        && !lingering)
                    {
                        results.Killers[m.Id] = (failed.KilledBy ?? uid, failed.Detail);
                        results.Failed[m.Id] = 0;
                    }
                    else if (r is not { Failed: 0, Cancelled: false } passed || passed.UnderRan(1))
                    {
                        // Out of budget proves nothing: a first run has all its JIT to do. Nor does a failure beside
                        // a worker that hasn't exited.
                        results.NoAnswer[m.Id] = 0;
                    }

                    // A worker that gave no answer, holds a cached failure, or exited on sibling overstay can't go on.
                    if (freshWorkers || r is null or { CarriedFrom: > 0 } or { WorkerExiting: true })
                    {
                        worker.Kill("alone-done");
                        // The kill is a signal: until the worker exits, it still has the ports its tests opened.
                        lingering |= worker.ExitCodeWithin(AloneExitWaitMs) is null;
                        worker = null;
                    }
                }
            }
            worker?.Kill("alone-done");
            worker?.ExitCodeWithin(AloneExitWaitMs);
        }));

        return results;
    }

    /// <summary>One group per set of tests and files that overlap. A mutant can change the name a test
    /// writes to, so one test can turn up under two names and still mustn't run twice at once.</summary>
    private static IEnumerable<List<(Mutant M, string Uid)>> GroupByCollision(IReadOnlyList<CollisionKill> kills)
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

        var runs = kills.SelectMany(k => k.Failures.Select(f => (k.M, f.Uid, f.On))).ToList();
        foreach (var (_, uid, file) in runs)
        {
            parent[Root("test:" + uid)] = Root("file:" + file);
        }
        return runs.GroupBy(r => Root("file:" + r.On), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Select(r => (r.M, r.Uid)).ToList());
    }

    /// <summary>Decides a cold mutant on the test that killed it last run, by <see cref="KillsAloneAsync"/>.
    /// Null means no kill here, and the cold run decides.</summary>
    public async Task<(string Uid, string? Detail)?> TryKnownKillerAsync(Mutant m, string[] uids, Activity? span,
        ColdBudget cold)
    {
        var (outcome, kill) = await KillsAloneAsync(m, uids, "known-killer", span, cold);
        span?.SetTag("known_killer", Tag(outcome));
        switch (outcome)
        {
            case Alone.Killed:
                Interlocked.Increment(ref Reads.Cold.KnownKills);
                TallyKiller(m, kill!.Value.Uid);
                return kill;
            case Alone.NoKill:
                Interlocked.Increment(ref Reads.Cold.KnownMisses);
                KnownKillerMissed[m.Id] = 0;
                return null;
            default:
                // Not a miss: the killer never decided anything, so it isn't marked as failing alone for the next run.
                return null;
        }
    }

    /// <summary>
    /// The cold probe: decides a cold mutant's kill in fresh workers started with it active, where a cold run
    /// would pay for the whole suite: a bare-exec cold run runs every test, though most kills come from one.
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

        Interlocked.Increment(ref Reads.Cold.ProbeMisses);
        span?.SetTag("probe", "no kill");
        return null;

        (string Uid, string? Detail) Probed((string Uid, string? Detail) kill, string how)
        {
            Interlocked.Increment(ref Reads.Cold.ProbeKills);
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
        if (ColdProbePlan.Shelved(Volatile.Read(ref Reads.Cold.ProbeMisses), Volatile.Read(ref Reads.Cold.ProbeKills)))
        {
            Interlocked.Increment(ref Reads.Cold.ProbeShelved);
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
    /// timeout, a carried exception or a collision), and only from tests that pass alone with no mutant active,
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

    /// <summary>Whether <paramref name="uids"/>, run in order in a worker of their own with no mutant active, all
    /// passed, and the first test that failed when one did. Neither when the run gave no such answer.</summary>
    public async Task<(bool Passed, string? FailedBy)> PassesUnmutatedAsync(string[] uids)
    {
        var (_, result) = await RunFreshAsync(0, uids, SweepTags.UnstableTestControl, TracePhase);
        if (result is not { Cancelled: false, Collision: null } r || r.UnderRan(uids.Length))
        {
            return (false, null);
        }

        if (uids is [var only])
        {
            Unmutated.Record(only, r);
        }
        else if (r.KilledBy is { } by)
        {
            Unmutated.FailedInSuite(by, r.Detail);
        }

        return (r.Failed == 0, r.KilledBy);
    }

    // Not a guard kill: the worker's mark covers the hosts whose failure text carries only the
    // exception's message, and the text check the rest.
    internal static bool IsCleanKill(RunResult? r) =>
        r is { Failed: > 0, Cancelled: false, CarriedFrom: 0, Collision: null, GuardKill: false } k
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
            Interlocked.Increment(ref Reads.Cold.KillersUntrusted);
        }
        return ok;
    }

    /// <summary>Runs <paramref name="uid"/> alone twice in <paramref name="worker"/> with no mutant active:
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

            // The second counts too: a test that can't pass twice fails a warm run whatever the mutant does.
            if (r.Failed > 0 || !r.UnderRan(1))
            {
                Unmutated.Record(uid, r);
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
    /// the tries cold admission let through.</param>
    internal async Task<(bool Started, RunResult? Result)> RunFreshAsync(int mutantId, string[] uids, string why,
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
    /// (<paramref name="fileOf"/>: one file standing for every file a test was seen to write).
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
            if (worker.ExitCodeWithin(AloneExitWaitMs) is null)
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
        (string Uid, int BudgetMs)[] tests, Activity? parent, int lane = 0, string? alone = null,
        bool cleanReplay = false)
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
            await worker.SendAsync(RunCommand.Format(mutantId, tmo, inact, envelope, tests, baseline.Skipped,
                cleanReplay: cleanReplay));
            sent = true;
            // When inline clean-replay is requested, the outer ceiling holds the deciding run plus up to three
            // replay-phase steps (initial replay, fresh-thread clean control, and fresh-thread kill confirmation),
            // each bounded by the inactivity window plus overstay grace.
            var maxReplayStep = (inact > 0 ? Math.Min(tmo, inact) : tmo) + 500L;
            var runBudget = cleanReplay ? (long)tmo + 3L * maxReplayStep : tmo;
            var line = worker.Prg
                // The worker's budget counts only the time a test runs, so the ceiling holds the suite's
                // set-up as well.
                ? await worker.ReadResRollingAsync($"RES {mutantId} ",
                    (int)Math.Min((long)budget.SetupMs + runBudget + ResGraceMs, int.MaxValue),
                    inact + ResGraceMs)
                : await worker.ReadUntilAsync($"RES {mutantId} ",
                    (int)Math.Min(runBudget + ResGraceMs, int.MaxValue)); // outer = budget + grace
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

    // A warm run's outcome for the systemic guard: answered, or a no-answer run with no test running (its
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
            Interlocked.Increment(ref Runs.RunsAnswered);
        }
        else if (worker.Prg && worker.LastRunEndedIdle)
        {
            Interlocked.Increment(ref Runs.SetupHardKills);
        }
        else
        {
            Interlocked.Increment(ref Runs.TestHardKills);
        }
    }

    /// <summary>How the runs went, as an immutable record: what the report reads, so it never holds the live
    /// scheduler.</summary>
    public SweepStats Stats() => new(Runs, HardKills.ToList(), new Dictionary<int, int>(BudgetOf), AloneTally, UnstableTally,
        ChangedSnapshots);
    // The largest a lane worker has grown, and the largest process of the run's own, both only ever
    // rising: a lane's size and a cold run's are what LaneSizing.Fits projects from.
    private long largestLaneBytes, largestProcessBytes;
    // Which starting lanes have published a size, by lane number: growth waits for every one still running.
    private bool[] laneMeasured = [];
    private volatile bool measureLanes;
    // A lane whose first worker never started: adding lanes then only repeats the failure.
    private volatile bool laneSpawnFailed;

    public async Task RunAsync(int workers, LaneGrowth? growth = null, Task? recheckPending = null,
        bool reserveLaneForRecheck = false)
    {
        Runs.LanesMax = workers;
        if (waiting.Count > 0)
        {
            recheckPending = routesKnown = QueueWaitingAsync(recheckPending ?? Task.CompletedTask);
        }
        var holdOne = reserveLaneForRecheck && workers > 1 && recheckPending is { IsCompleted: false };
        var initialWorkers = holdOne ? workers - 1 : workers;
        measureLanes = growth is not null && growth.Target > workers;
        var starting = Enumerable.Range(0, initialWorkers).Select(i => DriveAsync(i + 1)).ToList();
        var lanes = new List<Task>(starting);
        Task? reservedLane = null;
        if (holdOne)
        {
            reservedLane = ReleaseReservedLaneAsync(workers, recheckPending!, starting);
            lanes.Add(reservedLane);
        }
        if (measureLanes)
        {
            queue.Allowed = workers;
            laneMeasured = new bool[workers + 1];
            lanes.Add(GrowAsync(workers, growth!, starting, reservedLane, holdOne ? recheckPending : null));
        }

        // Every lane can end while mutants still wait for the recheck, on a worker it couldn't replace. The extra lane
        // below reads what the lanes left, so it has to start after those are queued.
        lanes.Add(MoreQueuedAsync());

        using var stopWatching = new CancellationTokenSource();
        // Only where a lane has neighbours: one lane alone starves no one.
        var watching = Spin is { } spin && (workers > 1 || measureLanes)
            ? WatchSpinAsync(spin, stopWatching.Token)
            : Task.CompletedTask;
        try
        {
            // What the lanes left is read on one more, but not on an abort, nor once the alone re-score stopped (its
            // caller scores what it left), nor where a lane's worker never started: another would only repeat that.
            await queue.RunAsync(lanes, DriveAsync,
                () => !abort.IsCancellationRequested && !stopAlone && !laneSpawnFailed);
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

        foreach (var note in Reads.Redecided.Notes(SharedSuspects.Count,
                     sharedFailures.Stopped ? SharedFailures<Mutant>.StopAfter : null))
        {
            ui.Note(note);
        }
    }

    /// <summary>Queues the <see cref="waiting"/> mutants once the overlapped recheck has ended, however it did.
    /// </summary>
    private async Task QueueWaitingAsync(Task recheck)
    {
        await Task.WhenAny(recheck);
        foreach (var m in waiting)
        {
            queue.Enqueue(new QueuedMutant(m, 0));
        }
    }

    /// <summary>Waits for the mutants held back for the overlapped recheck, and says whether they have been queued. False when
    /// none waited, or the run is aborting.</summary>
    private async Task<bool> MoreQueuedAsync()
    {
        if (waiting.Count == 0)
        {
            return false;
        }

        try
        {
            await routesKnown.WaitAsync(abort);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task ReleaseReservedLaneAsync(int laneNumber, Task recheckPending, IReadOnlyList<Task> starting)
    {
        await Task.WhenAny(recheckPending, Task.WhenAll(starting));
        if (recheckPending.IsCompleted && !abort.IsCancellationRequested && !queue.IsEmpty && !laneSpawnFailed)
        {
            await DriveAsync(laneNumber);
        }
    }

    /// <summary>Runs the first-touch fresh read for over-budget first-touch mutants that already survived warm before
    /// an overlapped recheck finished. Shares this sweep's shelf, control cache, stats and cold queue.</summary>
    public async Task ReadLateFirstTouchAsync(IReadOnlyList<Mutant> mutants, int workers)
    {
        if (mutants.Count == 0)
        {
            return;
        }

        // Prepopulate covTests before starting parallel lanes so workers only read the dictionary.
        foreach (var m in mutants)
        {
            covTests.TryAdd(m.Id, allCovering(m));
        }

        var pending = new ConcurrentQueue<Mutant>(mutants.OrderBy(m => m.Id));
        var lanes = Math.Clamp(workers, 1, mutants.Count);
        await Task.WhenAll(Enumerable.Range(0, lanes).Select(async i =>
        {
            var gap = new LaneGap(this);
            var lane = new Lane(this, i + 1, gap, worker: null!);
            try
            {
                while (!abort.IsCancellationRequested && pending.TryDequeue(out var m))
                {
                    var read = new MutantRead(this, lane, m, quietUi: true);
                    if (await read.DecideLateFirstTouchAsync() == AfterRead.EndLane)
                    {
                        break;
                    }
                }
            }
            finally
            {
                lane.Worker?.Kill("first-touch-done");
                gap.Close();
            }
        }));
    }

    /// <summary>Re-runs narrowed survivors against all of their covering tests in fresh workers after an overlapped
    /// recheck found the suite non-idempotent.</summary>
    public async Task RerunWidenedAsync(IReadOnlyList<Mutant> mutants, int workers)
    {
        foreach (var m in mutants)
        {
            // Withdraw the narrowed Survived verdict up front so an abort or failed worker start leaves the mutant
            // unscored rather than keeping a narrowed reading on a non-idempotent suite.
            ledger.Record(m.Id, MutantStatus.Pending);
        }

        if (mutants.Count == 0 || abort.IsCancellationRequested)
        {
            return;
        }

        foreach (var m in mutants)
        {
            Widen(m);
            covTests.TryAdd(m.Id, allCovering(m));
        }

        var rerunQueue = new LaneQueue<QueuedMutant>(mutants.OrderBy(m => m.Id).Select(m => new QueuedMutant(m, 0)));
        var lanes = Math.Clamp(workers, 1, mutants.Count);
        var spawnFailed = false;

        async Task DriveRerunAsync(int laneNumber)
        {
            var gap = new LaneGap(this);
            var lane = new Lane(this, laneNumber, gap, worker: null!, rerunQueue);
            try
            {
                await rerunQueue.ReadAsync(laneNumber, () => !abort.IsCancellationRequested && !Volatile.Read(
                        ref spawnFailed),
                    async entry =>
                    {
                        if (lane.Worker is null || ReferenceEquals(lane.Worker, lane.LastSized))
                        {
                            if (!await lane.ReplaceWorkerAsync("widened-non-idempotent", midMutant: true))
                            {
                                Volatile.Write(ref spawnFailed, true);
                                return false;
                            }
                        }

                        var read = new MutantRead(this, lane, entry.Mutant, quietUi: true, requeueQueue: rerunQueue,
                            attempt: entry.Attempt);
                        var next = await read.DecideAsync();
                        return next != AfterRead.EndLane
                            && (next != AfterRead.CheckWorker || await read.KeepOrRecycleWorkerAsync());
                    });
            }
            finally
            {
                lane.Worker?.Kill("widened-done");
                gap.Close();
            }
        }

        var rerunLanes = Enumerable.Range(0, lanes).Select(i => DriveRerunAsync(i + 1)).ToList();
        await rerunQueue.RunAsync(rerunLanes, DriveRerunAsync,
            () => !abort.IsCancellationRequested && !Volatile.Read(ref spawnFailed));
    }

    /// <summary>Samples each lane's worker every <see cref="SpinWatch.SampleMs"/> while the sweep runs, for the
    /// timeouts beside a spin. Says so once, the first time a lane spins.</summary>
    private async Task WatchSpinAsync(SpinWatch spin, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(SpinWatch.SampleMs), pool.Time, stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var at = pool.Time.GetElapsedTime(sweepBegan);
            foreach (var (lane, worker) in laneWorkers)
            {
                var ticks = worker.MutantRate.Fresh(Clock.NowMs(pool.Time), SpinWatch.SampleMs);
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
    /// <paramref name="lane"/>'s mutant ran.</summary>
    private bool BesideSpin(int lane, TimeSpan took)
    {
        var now = pool.Time.GetElapsedTime(sweepBegan);
        return Spin?.BesideSpin(lane, now - took, now) == true;
    }

    /// <summary>Re-reads memory every second while the sweep runs, and moves the lane count toward
    /// <paramref name="growth"/>'s target: one more lane while one more fits beside the cold runs: the ones that
    /// skip the memory check, or as many as are running when that is more (LaneSizing.Fits), and fewer when the lanes or the cold runs have grown past it, by
    /// letting the highest lanes stop after their current mutant. One lane a second, because a lane keeps
    /// growing after it starts. Starts once every starting lane still running has published a size, so the largest lane is known.</summary>
    private async Task GrowAsync(int workers, LaneGrowth growth, IReadOnlyList<Task> starting,
        Task? reservedLane = null, Task? waitForRecheck = null)
    {
        // Every lane by its number, 1 to the target: the starting ones, then those added here. A number
        // whose lane has ended is free again, so the numbers stay within the count the queue allows.
        var slots = new Task?[growth.Target + 1];
        for (var i = 0; i < starting.Count; i++)
        {
            slots[i + 1] = starting[i];
        }
        if (reservedLane is not null)
        {
            slots[workers] = reservedLane;
        }
        var fewest = growth.Target;
        var mostColdRuns = growth.ColdFreeRuns;
        var allStarting = reservedLane is null ? Task.WhenAll(starting) : Task.WhenAll(starting.Append(reservedLane));
        using var stopDelay = CancellationTokenSource.CreateLinkedTokenSource(abort);
        try
        {
            // Only while a starting lane is still draining the queue: once they have all ended, early or
            // not, growth stops rather than waiting on work that
            // nothing will take. A lane that couldn't start a worker stops it too.
            while (!abort.IsCancellationRequested && !NothingLeft && !laneSpawnFailed
                && !allStarting.IsCompleted)
            {
                await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(1), pool.Time, stopDelay.Token), allStarting);
                if (abort.IsCancellationRequested || NothingLeft || laneSpawnFailed || allStarting.IsCompleted)
                {
                    break;
                }
                // When a lane is held for an overlapped recheck, wait for the recheck to exit before growing past the
                // starting count.
                if (waitForRecheck is { IsCompleted: false })
                {
                    continue;
                }
                // One fast lane isn't enough: another may still be on a much larger first mutant.
                if (Enumerable.Range(1, starting.Count).Any(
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
                queue.Allowed = Math.Max(workers, next);
                if (next > running)
                {
                    var free = Enumerable.Range(1, growth.Target).First(
                        n => slots[n] is null or { IsCompleted: true });
                    slots[free] = DriveAsync(free);
                    Runs.LanesMax = Math.Max(Runs.LanesMax, running + 1);
                }
            }
        }
        catch (OperationCanceledException) { /* aborted: the lanes already running finish the story */ }
        finally
        {
            stopDelay.Cancel();
        }

        measureLanes = false;
        await Task.WhenAll(slots.OfType<Task>());
        // The fewest lanes memory allowed once it was measured: 0 when it never held the sweep below its target.
        var heldByMemory = fewest < growth.Target ? fewest : 0;
        ui.Note($"  lanes     : ran up to {Runs.LanesMax} warm lanes of {growth.Target}"
            + (heldByMemory > 0
                ? $"; memory allowed as few as {heldByMemory} (largest lane {Interlocked.Read(ref largestLaneBytes) >> 20} MB, "
                    + $"up to {mostColdRuns} cold runs at {Interlocked.Read(ref largestProcessBytes) >> 20} MB, "
                    + $"budget {growth.BudgetBytes >> 20} MB)"
                : ""));
    }

    /// <summary>What the lanes held before and after each mutant, and which classes grew them.</summary>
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

    /// <summary>Lanes whose worker was retired and whose replacement isn't up yet: cold admission keeps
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

    /// <summary>One lane: its worker, and what the lane knows of that worker across mutants.</summary>
    private sealed class Lane(
        WarmSweep sweep,
        int number,
        LaneGap gap,
        Worker worker,
        LaneQueue<QueuedMutant>? laneQueue = null)
    {
        public int Number => number;

        public Worker Worker
        {
            get;
            private set;
        } = worker;

        /// <summary>One drift watch per WORKER PROCESS: what it accumulates is that process's history, so every
        /// respawn — crash or recycle — starts a fresh one rather than carrying a dead worker's observations into a
        /// live one.</summary>
        public DriftDetector Drift
        {
            get;
            private set;
        } = new();

        /// <summary>The worker last read before a mutant: one not yet read is fresh, and says what a fresh lane
        /// holds.</summary>
        public Worker? LastSized
        {
            get;
            set;
        }

        /// <summary>Whether no mutant has run in <see cref="Worker"/> yet.</summary>
        public bool IsFresh => !ReferenceEquals(Worker, LastSized);

        /// <summary>Retires the worker and carries on in its replacement, with a drift watch of its own
        /// (<see cref="SwapWorkerAsync"/>). False when none started, and the lane ends.</summary>
        public async Task<bool> ReplaceWorkerAsync(string why, bool midMutant, bool ownFolder = false)
        {
            if (await sweep.SwapWorkerAsync(Worker, why, gap, number, midMutant, ownFolder, laneQueue) is not { } next)
            {
                return false;
            }

            Worker = next;
            Drift = new DriftDetector();
            return true;
        }
    }

    /// <summary>Retires <paramref name="worker"/> and starts its replacement: null when none started, or none was
    /// started because the run is aborting or, between mutants (not <paramref name="midMutant"/>), nothing is left
    /// to run. The sweep waits on every lane, so a worker started after the last mutant held its end for a whole
    /// worker start, the other lanes idle. The gap closes whether or not the replacement started, since a lane
    /// without one ends.</summary>
    /// <param name="ownFolder">The replacement decides something alone (a vet), so it gets a copy of the tests'
    /// folder no other process has run in even where lane workers share one. A swap mid-mutant always does,
    /// as does every swap on a sweep that gives each mutant a fresh worker (<see cref="FreshWorkerEach"/>).
    /// </param>
    private async Task<Worker?> SwapWorkerAsync(Worker? worker, string why, LaneGap gap, int lane, bool midMutant,
        bool ownFolder = false, LaneQueue<QueuedMutant>? laneQueue = null)
    {
        gap.Open();
        worker?.Kill(why);
        if (FreshEach)
        {
            // The kill is a signal: until the worker exits, it still has the ports its tests opened.
            worker?.ExitCodeWithin(AloneExitWaitMs);
        }
        if (abort.IsCancellationRequested || (!midMutant && (laneQueue?.IsEmpty ?? NothingLeft)))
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
                lane: !midMutant && !ownFolder && !FreshEach);
            if (next is not null && worker is not null)
            {
                Interlocked.Increment(ref Runs.Respawns);
            }

            return next;
        }
        finally
        {
            gap.Close();
        }
    }

    /// <summary>Leaves <paramref name="m"/> Pending for the cold phase, whose full-suite run decides it, and counts
    /// it under <paramref name="why"/>. Recorded before the enqueue, so the only writer that can follow is that
    /// cold run, and a Ctrl-C leaves it unscored. A <paramref name="coldVerdict"/> is recorded in the history as
    /// cold (<see cref="KillRecheckCold"/>).</summary>
    internal void DeferToCold(Mutant m, long elapsedMs, ColdReason why, bool coldVerdict)
    {
        ledger.Record(m.Id, MutantStatus.Pending, elapsedMs);
        Interlocked.Increment(ref ColdCounter(why));
        SentToCold.TryAdd(m.Id, why);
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

    /// <summary>Takes <paramref name="id"/> out of the count <see cref="DeferToCold"/> put it in, once the second pass
    /// routed it cold: a cold run is counted once, by what routed it.</summary>
    public void UncountSentToCold(int id)
    {
        if (SentToCold.TryGetValue(id, out var why))
        {
            Interlocked.Decrement(ref ColdCounter(why));
        }
    }

    /// <summary>The counter a mutant sent on to a cold run for <paramref name="why"/> is added to.</summary>
    private ref int ColdCounter(ColdReason why)
    {
        switch (why)
        {
            case ColdReason.WarmFirst:
                return ref Runs.ColdConfirmations;
            case ColdReason.Unreached:
                return ref Reads.Unreached.ToCold;
            case ColdReason.FirstTouchRead:
                return ref Reads.FirstTouch.ToCold;
            case ColdReason.UnreachedFreshNever:
                return ref Reads.Unreached.FreshNeverToCold;
            case ColdReason.UnreachedFirstFresh:
                return ref Reads.Unreached.FirstFreshToCold;
            case ColdReason.CleanReplay:
                return ref Reads.Replay.ToCold;
            default:
                return ref Reads.History.KillsToCold;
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

    /// <summary>Promotes remaining unclaimed mutants in a file whose mutant poisoned a worker into the
    /// fresh-preferring queue, so replacement fresh workers read them first instead of poisoning a dirty worker
    /// and respawning twice.</summary>
    private void PromotePoisonedFile(string file)
    {
        if (sweepKind != SweepKind.Scoring || !poisonedFiles.TryAdd(file, 0))
        {
            return;
        }

        foreach (var other in warmByFile[file])
        {
            if (!warmById.ContainsKey(other.Id)
                || waitingIds.Contains(other.Id)
                || startedMutants.ContainsKey((other.Id, 0))
                || mutantClaim.ContainsKey(other.Id)
                || !promotedFresh.TryAdd(other.Id, 0))
            {
                continue;
            }

            queue.EnqueueFresh(new QueuedMutant(other, 0));
        }
    }

    /// <summary>Whether a kill of <paramref name="mutantId"/> would trigger a fresh-worker re-read unless its first
    /// reading already runs in a fresh worker.</summary>
    internal bool PrefersFreshWorker(int mutantId) =>
        ((!CleanReplayOn && confirmCold.Contains(mutantId) && !typeInitFirst.Contains(mutantId))
            || rereadKills.Contains(mutantId))
            && !trustedKills.Contains(mutantId)
        || survivedLastRun.Contains(mutantId);

    /// <summary>What the history and the routing say about <paramref name="m"/>, for <see cref="RecheckPlan"/>.</summary>
    private MutantPriors PriorsOf(Mutant m) =>
        IsLeftToFirstTouch(m)
            ? Priors(m) with { WarmFirst = false, TypeInitFirst = false, RereadKill = baseline.OffFlow.Contains(m.Id) }
            : Priors(m);

    private MutantPriors Priors(Mutant m) =>
        new(confirmCold.Contains(m.Id), rereadKills.Contains(m.Id), typeInitFirst.Contains(m.Id),
            trustedKills.Contains(m.Id), knownKillers.GetValueOrDefault(m.Id), survivedLastRun.Contains(m.Id),
            killedLastRun.Contains(m.Id), FirstTouchLeftWarm.Contains(m.Id));

    // Warm-first for a type initializer when it was routed, and first-touch once the overlapped recheck landed: the
    // first-touch read decides it, as SuiteRoutes.Settle routes it.
    private bool IsLeftToFirstTouch(Mutant m) => typeInitFirst.Contains(m.Id) && FirstTouchLeftWarm.Contains(m.Id);

    private async Task DriveLaneAsync(int number, LaneGap gap)
    {
        // A worker started for an empty queue only holds up the sweep's end: a lane added as the queue drained.
        if (NothingLeft)
        {
            return;
        }

        // A sweep that reads each mutant where nothing ran before it starts its lanes in copies of their own too.
        var first = await pool.SpawnAsync(why: sweepKind == SweepKind.Scoring ? "lane" : SweepTag,
            lane: !FreshEach);
        if (first is null)
        {
            laneSpawnFailed = true;
            return;
        }

        Interlocked.Increment(ref lanesStarted);
        var lane = new Lane(this, number, gap, first);

        async Task<bool> ReadOneAsync(QueuedMutant entry)
        {
            var m = entry.Mutant;
            // Skip duplicate queue entries left behind when a mutant was promoted into the fresh-preferring queue.
            if (!startedMutants.TryAdd((m.Id, entry.Attempt), 0))
            {
                return true;
            }

            // A mutant claimed warm stays warm across a timeout requeue; only one claimed cold by an overlapped
            // recheck before its first warm run is skipped here.
            if (!ClaimForWarm(m.Id))
            {
                if (!auditPass)
                {
                    ui.WarmFinished(number, m, MutantStatus.Pending, coopTimeout: false, hardKill: false,
                        guardKill: false);
                }
                return true;
            }
            var read = new MutantRead(this, lane, m, attempt: entry.Attempt);
            var next = await read.DecideAsync();
            if (next == AfterRead.RunAllTests)
            {
                Widen(m);
                if (!await lane.ReplaceWorkerAsync("narrowed-in-doubt", midMutant: true))
                {
                    return false;
                }
                read = new MutantRead(this, lane, m, attempt: entry.Attempt);
                next = await read.DecideAsync();
            }
            if (entry.Attempt > 0 || !requeuedOnce.ContainsKey(m.Id))
            {
                MarkWarmFinished(m);
            }
            return next != AfterRead.EndLane
                && (next != AfterRead.CheckWorker || await read.KeepOrRecycleWorkerAsync());
        }

        Task<bool> ReadQueueAsync() =>
            queue.ReadAsync(number, () => !abort.IsCancellationRequested && !stopAlone, ReadOneAsync,
                () => lane.IsFresh);

        // Twice at most: what waited for the recheck goes into the queue once.
        if (!await ReadQueueAsync() || (await MoreQueuedAsync() && !await ReadQueueAsync()))
        {
            return;
        }

        // On abort the worker may already be gone (shared SIGINT) — a broken pipe on the
        // polite goodbye must not fault the sweep.
        try
        {
            await lane.Worker.ByeAsync();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            lane.Worker.Kill("bye-failed");
        }
    }
}
