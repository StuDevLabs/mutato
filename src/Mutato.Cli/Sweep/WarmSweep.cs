using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Mutato.Cli.Coverage;
using Mutato.Cli.History;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Tracing;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Sweep;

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
    /// on one lane once nothing else runs.</summary>
    AloneRescore
}

// The warm phase: coverage-filtered mutants sharded across N worker lanes.
// A mutant that hangs (a delay or wait that BLOCKS rather than spins, which the
// loop guard can't catch) is a TIMEOUT
// KILL. The budget is ADAPTIVE per mutant: k × the baseline runtime of its
// covering tests, floored/ceilinged — so a mutant covered by fast tests is
// killed in ~2s while a genuinely slow one gets headroom (no false timeouts).
// The worker cancels cooperatively at that budget (no respawn where the test
// honours cancellation); only truly-stuck native waits hit the orchestrator's
// outer deadline and get hard-killed + respawned.
internal sealed class WarmSweep
{
    /// <summary>Whether a sweep reads each mutant in a worker no other mutant ran in: the rechecks that re-decide a
    /// reading, and have no clean replay or unreached re-read of their own to catch what an earlier mutant left
    /// cached.</summary>
    public static bool FreshWorkerEach(SweepKind kind) =>
        kind is SweepKind.SharedFailureRecheck or SweepKind.AloneRescore;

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
    public int KnownKills, KnownKillMisses, KnownKillersUntrusted, KillsTrusted;
    // The cold probe's tally: the tests that have killed mutants of each declaring type this run, and how often.
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, int>> killersByType =
        new(StringComparer.Ordinal);
    // ProbeKills: cold mutants the probe killed. ProbeMisses: those it tried and couldn't, so the suite decided
    // them. ProbeShelved: those it didn't try because too many before them missed.
    public int ProbeKills, ProbeMisses, ProbeShelved;
    private readonly Dictionary<string, double> caseMs;
    // The coverage pass's tests that skip themselves at run time: each RUN marks them, and a run's skips
    // count as having run for those alone.
    private readonly CoverageData baseline;
    private readonly IReadOnlyDictionary<int, string[]> knownKillers;
    // Kills the history saw before on the same known test: no second reading when this run's repeats it.
    private readonly IReadOnlySet<int> trustedKills;
    // Warm mutants the history saw survive last run: a kill now is read again in a fresh worker.
    private readonly IReadOnlySet<int> survivedLastRun;
    public int SurvivorRechecks, SurvivorKillsOverturned;
    // Warm mutants the history saw killed under the same code and tests: a survivor now is read again in a
    // fresh worker, where no earlier mutant has filled a cache the mutant would build.
    private readonly IReadOnlySet<int> killedLastRun;
    public int KillRechecks, KillRechecksOverturned, KillRechecksToCold;

    /// <summary>Warm survivors read again in a fresh worker because their own point didn't run in some or all of their
    /// passing tests, how many of them never ran it at all, and how many still didn't in the fresh worker; how
    /// many were killed there, and how many of those kills nothing vouched for, so a cold run decides; and how many of
    /// those that didn't run it in the fresh worker either passed there, so a cold run decides them too; and the
    /// survivors that never ran their point in their first run, already in a fresh worker, sent to a cold run.
    /// </summary>
    public int UnreachedRechecks, UnreachedNever, UnreachedFreshNever, UnreachedOverturned, UnreachedToCold, UnreachedFreshNeverToCold, UnreachedFirstFreshToCold;

    /// <summary>The unreached recheck is on unless MUTATO_UNREACHED_RECHECK=0.</summary>
    public static readonly bool UnreachedRecheckOn = EnvKnobs.UnreachedRecheck.Value != "0";

    /// <summary>First-touch survivors left warm read again in a fresh worker, how many of those ran more tests
    /// than their own covering ones, how many still didn't run their own code there, how many were killed there, and
    /// how many of those kills nothing vouched for, so a cold full-suite run decides.</summary>
    public int FirstTouchReads, FirstTouchReadsWidened, FirstTouchReadNever, FirstTouchReadKills, FirstTouchReadToCold;

    /// <summary>First-touch reads whose kill was voided: the file's tests also failed in the read's order with
    /// no mutant active, so the warm pass stands.</summary>
    public int FirstTouchReadsVoided;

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
    public int CleanReplays, CleanReplayFails, CleanReplayOverturned, CleanReplayRecycles, CleanReplaysTrusted, CleanReplayUnreplayable;
    /// <summary>Re-decided fresh after a failed clean replay, whose covering tests all passed there, so a cold
    /// full-suite run decides between an earlier mutant's leftovers and state the mutant builds up itself.</summary>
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
    /// <summary>Mutants whose known killer didn't kill alone, for the history to stop trying.</summary>
    public readonly ConcurrentDictionary<int, byte> KnownKillerMissed = new();
    /// <summary>Survivors the unreached recheck or the first-touch read would have read again but didn't
    /// settle: it was off, the run aborted first, or the read was voided. The history leaves them unrecorded, so a
    /// later run reads them rather than reusing a verdict that tested nothing.</summary>
    public readonly ConcurrentDictionary<int, byte> Unread = new();

    // Sweep-mechanics counters, frozen into a SweepStats by Stats() once RunAsync completes.
    public long WarmMs;
    public int TimeoutKilled, CrashKilled;
    /// <summary>Warm runs that answered, runs hard-killed with no test running (in the suite's set-up or teardown),
    /// and runs hard-killed otherwise. Only the second: every warm run stuck in the suite's set-up or teardown, so its hard
    /// kills say nothing about the mutants, and the run gives no score.</summary>
    public int RunsAnswered, SetupHardKills, TestHardKills;
    /// <summary>Every replacement worker a lane started (<see cref="SwapWorkerAsync"/>): after a hard kill, a
    /// recycle, or to read a mutant again fresh. The recycle counters below say why for some of them.</summary>
    public int Respawns;
    // Passed-count gate: reruns triggered by a would-be-survivor shortfall,
    // and the mutants whose covering tests never ran even after the rerun (scored Killed,
    // never a clean survivor).
    public int Requeued, UnderRanKilled;
    // Warm-first mutants this sweep could not kill, sent on to the cold phase.
    public int ColdConfirmations, WarmFirstRechecks, OffFlowRechecks;
    // Drift watch: workers recycled on sustained rerun drift, workers recycled on a
    // burst of timeouts across distinct mutants, and mutants re-scored once by requeue-once.
    // All zero on a healthy run — which is what the CI guard asserts.
    public int DriftRecycles, BurstRecycles, TimeoutRequeues;

    // Lanes that have started a worker; with lanesBetweenWorkers, what Lanes reads.
    private int lanesStarted;

    /// <summary>Lane workers replaced for holding more than <see cref="LaneCeilingBytes"/>.</summary>
    public int MemoryRecycles;

    /// <summary>What a lane may hold after a mutant before it is replaced (<see cref="MemoryPlan.LaneCeilingBytes"/>);
    /// 0 for no ceiling.</summary>
    public long LaneCeilingBytes;

    private int memoryRecycleWarned;
    // Carried-exception contamination (see CarriedExceptions): kills re-decided in a fresh
    // worker because the first reading failed on an exception an earlier mutant threw, and
    // how many of those the fresh reading overturned.
    public int CarriedRedecided, CarriedOverturned;
    // The same watch for a failure repeated word for word: kills re-decided in a fresh worker because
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

    /// <summary>The first-touch mutants the scan left in a warm lane over its reroute budget, which the
    /// unreached recheck leaves to the first-touch read; set for the scoring sweep.</summary>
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
    /// over (<see cref="AloneRescore"/>).</summary>
    public readonly ConcurrentDictionary<int, HeldKill> HeldForAlone = new();

    /// <summary>Mutants the alone re-score left unscored: no test of theirs started there either.</summary>
    public int NoTestTwice;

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
    private readonly Stopwatch sweepClock = Stopwatch.StartNew();
    private int spinWarned;

    // The alone re-score's run of reads that confirmed their kill, and whether it reached AloneRescore.StreakToStop:
    // the lane then takes no more mutants, and those left keep the kill they were first read with.
    private readonly AloneStreak aloneStreak = new();

    /// <summary>How the alone re-score's readings ended, as it read them: hung again (hard-killed or timed out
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

    /// <summary>How the alone re-score of <see cref="HeldForAlone"/> came out.</summary>
    public AloneRescoreTally AloneTally;

    /// <summary>Every warm run of the sweep so far was hard-killed with no test running, as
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
            // the mutant last run goes first: bail then stops on it, where fastest-first would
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
        // The audit pass inverts it — SPT — for one reason: it must not reproduce the
        // first pass's lane composition, or it would re-derive the same contaminated verdicts
        // and report a clean bill of health. Inverting guarantees a different mutant reaches
        // each type first in each lane, which is exactly the variable under test. It costs
        // the LPT drain-tail optimisation, which the audit (a fraction of the catalog, run
        // while the cold phase is still going) can afford.
        // The alone re-score keeps its caller's order, most doubtful first, since it may stop part way.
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
                // The worker's budget counts only the time a test runs, so the ceiling holds the suite's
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
    /// timeouts beside a spin. Says so once, the first time a lane spins.</summary>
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
    /// <paramref name="lane"/>'s mutant ran.</summary>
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
            // not, growth stops rather than waiting on work that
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

    /// <summary>Retires <paramref name="worker"/> and starts its replacement: null when none started, or none was
    /// started because the run is aborting or, between mutants (not <paramref name="midMutant"/>), nothing is left
    /// to run. The sweep waits on every lane, so a worker started after the last mutant held its end for a whole
    /// worker start, the other lanes idle. The gap closes whether or not the replacement started, since a lane
    /// without one ends.</summary>
    /// <param name="ownFolder">The replacement decides something alone (a vet), so it gets a copy of the tests'
    /// folder no other process has run in even where lane workers share one. A swap mid-mutant always does,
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
        // The worker last read before a mutant: one not yet read is fresh, and says what a fresh lane holds.
        Worker? lastSized = null;

        while (!abort.IsCancellationRequested && lane <= allowedLanes && !stopAlone && queue.TryDequeue(out var m))
        {
            var tmo = budget.AdaptiveMs(covTests[m.Id]);
            var inact = budget.InactivityMs(covTests[m.Id]);
            var envelope = budget.EnvelopeCeiling(covTests[m.Id]);
            // What a hang's deciding run is measured against: the covering tests' own time, when the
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

            // The worker the mutant runs in, what it held before, and what right after its last run there:
            // before any clean replay in it, and read again when the mutant moves to a fresh worker, so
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

            // Passed-count gate: before trusting a would-be Survivor, the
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
            // The mutant's reading in the worker it ran in is kept before that one goes; the fresh one is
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

            // A shared-failure recheck, and the alone re-score, decide each mutant where nothing has run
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

            // Nothing ran in this worker before this mutant: what its tests find cached, the mutant built.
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
            // A warm-first mutant's kill only stands if it repeats in a fresh worker. Its
            // alternative is a cold run that can answer for itself, so nothing forces us to keep
            // a reading an earlier mutant may have caused. Mutants here sit in pooled and
            // teardown state, where a lane's leftovers are likeliest to show. A hard-kill is
            // re-read too: its worker is gone either way, and the cold run costs a whole suite.
            // ... unless the history saw this kill before, by the same test: the verdict is Killed whichever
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
            // A kill of a mutant last run saw survive repeats in a fresh worker too: a lane's leftovers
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
            // A survivor of a mutant last run saw killed, under the same code and tests, repeats in a fresh worker:
            // a cache an earlier mutant filled in this worker can hide what the mutant changes, which a
            // second unmutated pass doesn't always see (which test fills it first moves between runs).
            bool killRecheck = carriedFrom == 0 && !confirmCold.Contains(m.Id) && killedLastRun.Contains(m.Id)
                && !abort.IsCancellationRequested && res is { Failed: 0, Cancelled: false } survived
                && !survived.UnderRan(tests.Length);
            // A survivor whose own mutation point didn't run while it was active, in any of its passing tests or
            // in some of them: its covering tests reached it in the coverage pass, but this worker holds what that code
            // builds (a pattern cache, a table filled on first use) from an earlier mutant's run, so those passes tested
            // nothing. It is read again in a fresh worker, where the mutant is active before anything is cached, and a
            // kill there is vetted as a kill recheck's is. The first-touch scan finds code that runs only once per
            // process; this finds what it can't: a cache keyed on input, which other tests keep reaching, and a
            // suite the scan stands down on. The first-touch mutants it left warm over its budget
            // are left out: they're already out of the score as unverified, and a fresh read decides few of them,
            // since their covering tests are whichever filled the cache first; the first-touch read decides them.
            bool unreachedSurvivor = !killRecheck && sweepKind == SweepKind.Scoring && !FirstTouchLeftWarm.Contains(
                m.Id)
                && carriedFrom == 0 && !confirmCold.Contains(m.Id) && !ranFresh && !abort.IsCancellationRequested
                && res is { Failed: 0, Cancelled: false } untested && !untested.UnderRan(tests.Length)
                && untested.Reach.UnreachedTests != 0;
            bool unreachedRecheck = unreachedSurvivor && UnreachedRecheckOn;
            // The same survivor, its point not run in any of its tests, read first in a fresh worker: that was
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

            // A survivor among the first-touch mutants the scan left warm over its reroute budget: the warm
            // worker held what its code builds before it was active, so its pass tested nothing. It is read again in
            // a fresh worker, where the mutant is active before anything is cached, with every test covering a
            // warm mutant in its source file: its own covering tests are whichever filled the cache first, seldom
            // the one that would see it. A kill there is vetted as a kill recheck's is. A survivor stays unverified:
            // a suite whose tests depend on what ran before them passes a subset in a
            // fresh worker that the whole suite would fail. A first-touch survivor the history saw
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
            // Clean replay: the kill's failing test runs again in this worker with no mutant active. A pass
            // means the test needed the mutant to fail. A failure on a first warm reading means something this
            // worker holds fails it whatever the mutant does, usually an object an earlier mutant was active
            // while it was built and cached, which then fails every later mutant's run of that test. Neither
            // the message nor the killer tells such a kill apart, and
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
                            // a pooled dictionary that is never cleared does: the damage shows only
                            // in tests that run after enough of it, which the covering tests alone may not be (the
                            // baseline reaches that code once in ten returns, so the tests it breaks don't cover
                            // it). Only the whole suite tells the two apart, so a cold full-suite run decides, as it
                            // does a fresh read's unvouched kill.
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

            // A failure another mutant's kill already had word for word: the same test, the same whole
            // message, from another file or this worker. Usually the test covers both and fails alike, but it can be
            // a line from an earlier run's teardown in the same worker, written into a console a test was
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
                // Not a survivor's fresh read: its kill has a vet of its own to pass.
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

            // The fresh read of a survivor is the one fresh reading that turns a warm pass into a kill, so its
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
            // An unreached survivor whose point didn't run in the fresh worker either: no cache explains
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
            // the read left out would have reset what the first left behind. Neither a clean replay nor the test
            // passing alone rules that out, so the
            // file's tests also run once, in the read's order, in a worker of their own with no mutant active. A
            // failure there voids the read: the warm pass stands, unverified, as it would without the read, rather
            // than sending every mutant of the file to a cold run.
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
            // Which path decided this verdict, for the report's statusReason: a mutant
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
                    // full-suite run decides.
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
                    var exitCode = worker.ExitCodeWithin(WarmKills.CrashExitWaitMs);
                    var ranMs = worker.Prg ? Math.Max(0, lastRunMs - worker.LastRunIdleMs) : lastRunMs;
                    // A run killed with no test running is measured by nothing: it was stuck in the suite's
                    // set-up or teardown, which no budget counts, so the history can't reuse it as a hang. One
                    // killed in a test is measured by the time its tests ran, as the worker's budget is.
                    var overrun = worker.Prg && worker.LastRunEndedIdle && exitCode is null
                        ? 0
                        : WarmKills.HardKillOverrun(exitCode, worker.Prg, ranMs, tmo, inact,
                            expectedMs, budget.TrySlowestMs(covTests[m.Id], out var slowestMs) ? slowestMs : null,
                            OverstayOverrun());
                    var noTest = worker.Prg && !worker.LastRunStarted;
                    var killed = new Verdict(MutantStatus.Killed, t.ElapsedMilliseconds, "hard-killed past its budget",
                        // No RES at all: which of crash, silence or budget ended it, as the overrun reads it.
                        Reason: $"{path}: hard-killed — the worker returned no verdict: "
                            + WarmKills.HardKillCause(exitCode, worker.Prg, worker.LastRunEndedIdle, ranMs, tmo, inact,
                                ResGraceMs),
                        Overrun: overrun);
                    // What a busy machine had to slow the run by to end it so: the overstaying test's own
                    // margin when the worker named it, the run's otherwise.
                    var margin = exitCode == WorkerExit.Overstay && worker.LastRunOverstayed is { } named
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
                        // unscored. Not a crash of the worker's own, which is the mutant's doing.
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
                            // kill.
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
            // A kill a deadline guard ended, not an assertion: a timeout by another name.
            var deadlineKill = IsGuardKill(r) || r is { Cancelled: false, Failed: > 0 }
                && r.Detail?.Contains(nameof(MutationTimeoutException), StringComparison.Ordinal) == true;
            // Alone, an answer with no test of the mutant's own run is no verdict, as a hard kill before one is:
            // left unscored, never the under-run's or the timeout's Killed.
            bool noTestAlone = sweepKind == SweepKind.AloneRescore
                && AloneRescore.AnsweredNoTest(r, worker.Prg, worker.LastRunStarted);
            // Alone, a cooperative timeout in a test or a deadline guard's kill is hung again. Whether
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
                // point the fresh read didn't run either.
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
                // fresh worker: the whole suite decides whether the mutant's own build-up or a leftover failed it.
                // Recorded as a cold verdict, as a fresh read's unvouched kill is.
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
                // other lanes on its first, or either beside another lane's spin: a neighbour's mutant can do that,
                // so no verdict yet. Read again alone once the sweep is over.
                status = MutantStatus.Pending;
                var overrun = WarmKills.TimeoutOverrun(lastRunMs, tmo, expectedMs, OverstayOverrun());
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
                    overrun: r.Cancelled ? WarmKills.TimeoutOverrun(lastRunMs, tmo, expectedMs, OverstayOverrun()) : 0);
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

            // Alone, the read confirmed the kill unless it survived or stayed unscored.
            if (sweepKind == SweepKind.AloneRescore)
            {
                ReadAlone(m, confirmed: status == MutantStatus.Killed);
            }

            if (ReferenceEquals(worker, sizedWorker))
            {
                ObserveMutant();
            }

            var held = MeasureLane(worker, lane);

            // The drift watch. Budgets never move, so this
            // is what NOTICES: a worker whose reruns are quietly GROWING away from the
            // coverage pass's timings is retired before it starts squeezing the mutants
            // behind it. Growth, not height: a flat multiplier is contention, which belongs to
            // the machine and which recycling only makes worse.
            var recycle = DriftVerdict.None;
            if (r.Cancelled)
            {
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
                // it re-times-out wherever it lands next and keeps its Killed.
                // Not a fresh read's timeout sent on to a cold run: that run decides it, and a warm rerun
                // as well would race it for the verdict. Nor one read alone, with nothing to move past.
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
                // watchdog's, not the worker's pace, and far above its prediction. Read
                // as a rerun, a few in one window would recycle healthy workers.
                drift.CompletedUnmeasurable();
            }
            else if (drift.Completed(lastRunMs,
                budget.TryPredictedMs(ranUids, out var predicted) ? predicted : null))
            {
                recycle = DriftVerdict.SustainedDrift;
                Interlocked.Increment(ref DriftRecycles);
            }

            // A lane holding more than its share of the memory is replaced between mutants, as a drifting
            // one is, so a cold run beside it still fits.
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
