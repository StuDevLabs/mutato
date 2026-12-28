namespace Mutato.Cli.Sweep;

/// <summary>
/// How the warm sweep's runs went: lane time, how readings ended, the workers replaced and why, and the mutants sent
/// on to the cold phase. The lanes add to these fields as they go, with <see cref="Interlocked"/> on the field itself;
/// <see cref="WarmSweep.Stats"/> freezes them once the sweep is over.
/// </summary>
internal struct WarmRunStats
{
    /// <summary>Lane time spent reading mutants.</summary>
    public long WarmMs;

    /// <summary>Mutants scored by a cooperative timeout, and by a hard kill.</summary>
    public int TimeoutKilled, CrashKilled;

    /// <summary>Mutants scored by a deadline guard's kill: a failing test the guard caused by stopping a wait, so a
    /// timeout by another name, though not one of <see cref="TimeoutKilled"/>.</summary>
    public int GuardKilled;

    /// <summary>Warm runs that answered, runs hard-killed with no test running (in the suite's set-up or teardown),
    /// and runs hard-killed otherwise. Only the second: every warm run stuck in the suite's set-up or teardown, so its
    /// hard kills say nothing about the mutants, and the run gives no score.</summary>
    public int RunsAnswered, SetupHardKills, TestHardKills;

    /// <summary>Every replacement worker a lane started (<see cref="WarmSweep.SwapWorkerAsync"/>): after a hard kill,
    /// a recycle, or to read a mutant again fresh. The recycle counts say why for some of them.</summary>
    public int Respawns;

    /// <summary>Passed-count gate: reruns of a would-be survivor whose covering tests under-ran, and the mutants whose
    /// covering tests never ran even after the rerun (scored Killed, never a clean survivor).</summary>
    public int Requeued, UnderRanKilled;

    /// <summary>Warm-first mutants this sweep could not kill, sent on to the cold phase; and kills read twice, of
    /// warm-first and of off-flow mutants.</summary>
    public int ColdConfirmations, WarmFirstRechecks, OffFlowRechecks;

    /// <summary>How <see cref="OffFlowRechecks"/> ended: the test that failed first failed again, another failed, the
    /// covering tests all passed, or no failing test was named (a timeout, a crash, tests that never ran). Short of the
    /// total when the run was aborted mid-read.</summary>
    public int OffFlowSameKiller, OffFlowOtherKiller, OffFlowPassed, OffFlowNoKiller;

    /// <summary>Drift watch: workers recycled on sustained rerun drift, workers recycled on a burst of timeouts across
    /// distinct mutants, and mutants re-scored once by requeue-once. All zero on a healthy run, which is what the CI
    /// guard asserts.</summary>
    public int DriftRecycles, BurstRecycles, TimeoutRequeues;

    /// <summary>The most lanes the sweep ran at once.</summary>
    public int LanesMax;

    /// <summary>How the alone re-score's readings ended, as it read them: hung again (hard-killed or timed out in a
    /// test), the worker crashed on its own, or killed as an under-run.</summary>
    public int AloneHung, AloneCrashed, AloneUnderRan;

    public readonly WarmRecycles Recycles => new(DriftRecycles, BurstRecycles, TimeoutRequeues);

    /// <summary>Every warm run of the sweep so far was hard-killed with no test running.</summary>
    public readonly bool Systemic => RunsAnswered == 0 && TestHardKills == 0 && SetupHardKills > 0;

    /// <summary>Every warm run of the sweep was hard-killed with no test running: stuck in the suite's set-up, not on
    /// a mutant, so its kills score nothing. The number of those runs, or 0.</summary>
    public readonly int SystemicHardKills => RunsAnswered == 0 && TestHardKills == 0 ? SetupHardKills : 0;

    /// <summary>Two sweeps as one: counts add, the widest sweep's lanes stand.</summary>
    public readonly WarmRunStats Plus(in WarmRunStats o) => new()
    {
        WarmMs = WarmMs + o.WarmMs,
        TimeoutKilled = TimeoutKilled + o.TimeoutKilled,
        CrashKilled = CrashKilled + o.CrashKilled,
        GuardKilled = GuardKilled + o.GuardKilled,
        RunsAnswered = RunsAnswered + o.RunsAnswered,
        SetupHardKills = SetupHardKills + o.SetupHardKills,
        TestHardKills = TestHardKills + o.TestHardKills,
        Respawns = Respawns + o.Respawns,
        Requeued = Requeued + o.Requeued,
        UnderRanKilled = UnderRanKilled + o.UnderRanKilled,
        ColdConfirmations = ColdConfirmations + o.ColdConfirmations,
        WarmFirstRechecks = WarmFirstRechecks + o.WarmFirstRechecks,
        OffFlowRechecks = OffFlowRechecks + o.OffFlowRechecks,
        OffFlowSameKiller = OffFlowSameKiller + o.OffFlowSameKiller,
        OffFlowOtherKiller = OffFlowOtherKiller + o.OffFlowOtherKiller,
        OffFlowPassed = OffFlowPassed + o.OffFlowPassed,
        OffFlowNoKiller = OffFlowNoKiller + o.OffFlowNoKiller,
        DriftRecycles = DriftRecycles + o.DriftRecycles,
        BurstRecycles = BurstRecycles + o.BurstRecycles,
        TimeoutRequeues = TimeoutRequeues + o.TimeoutRequeues,
        LanesMax = Math.Max(LanesMax, o.LanesMax),
        AloneHung = AloneHung + o.AloneHung,
        AloneCrashed = AloneCrashed + o.AloneCrashed,
        AloneUnderRan = AloneUnderRan + o.AloneUnderRan,
    };
}
