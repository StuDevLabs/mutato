using Mutato.Cli.Tracing;

namespace Mutato.Cli.Sweep;

/// <summary>A process serving runs of the suite's tests, one at a time (<see cref="IWorkerPool"/>).</summary>
internal interface IWorker : ITracedWorker
{
    /// <summary>It says which test is running, so a hang shows as silence and a run says whether a test
    /// started.</summary>
    bool ReportsProgress
    {
        get;
    }

    /// <summary>Runs <paramref name="command"/>'s tests with its mutant active, and says how that ended. Never throws
    /// for a worker that died: that is a run with no answer.</summary>
    /// <param name="setUpMs">What the suite's set-up may take on top of the command's own budgets, which count only the
    /// time a test runs.</param>
    Task<WorkerRun> RunAsync(RunCommand command, int setUpMs);

    /// <summary>The exit code, if the process exits within <paramref name="waitMs"/>; null while it still runs, and
    /// <see cref="int.MinValue"/> when it exited but its code can't be read.</summary>
    int? ExitCodeWithin(int waitMs);

    /// <summary>The end of what it wrote to stderr, once it has exited.</summary>
    Task<string?> StderrTailAsync();

    /// <summary>CPU used so far, the most memory held, and what it holds now. Null once it has exited.</summary>
    (TimeSpan Cpu, long PeakBytes, long Bytes)? Usage();

    /// <summary>Makes the next <see cref="Usage"/>'s peak what it reached since now. False where it can't.</summary>
    bool ResetPeak();

    /// <summary>How fast the active mutant's own code is running, for the spin watch.</summary>
    TickRate MutantRate
    {
        get;
    }

    /// <summary>Asks the worker to leave, and makes sure it does.</summary>
    Task ByeAsync();

    /// <param name="why">Why it's being killed, for the run trace.</param>
    void Kill(string why = "killed");
}

/// <summary>How one run in a worker ended.</summary>
/// <param name="Answer">What the worker answered; null when it gave no answer: it crashed, ended itself, or was still
/// silent when its time ran out.</param>
/// <param name="Sent">The worker took the command. False when it was gone before it could.</param>
internal sealed record WorkerRun(RunResult? Answer, bool Sent = true)
{
    /// <summary>What a worker gets past a run's own budget to answer before the run counts as unanswered.</summary>
    public const int GraceMs = 1500;

    /// <summary>A test started. A run that ended without one never got past its set-up, which says nothing about the
    /// mutant. Only from a worker that reports progress.</summary>
    public bool TestStarted
    {
        get; init;
    }

    /// <summary>No test was running when the run ended: it was in the suite's set-up or teardown. Only from a worker
    /// that reports progress.</summary>
    public bool EndedIdle
    {
        get; init;
    }

    /// <summary>The time spent with no test running, which the worker's budget counts none of: the set-up before the
    /// first test and the gaps between tests. Measured from heartbeats, so a gap reads up to one interval
    /// short.</summary>
    public long IdleMs
    {
        get; init;
    }

    /// <summary>The test the worker's watchdog ended the run on for overstaying its own budget, if it named
    /// one.</summary>
    public string? Overstayed
    {
        get; init;
    }
}
