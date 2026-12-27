namespace Mutato.Cli.Sweep;

/// <summary>
/// The seam between the sweep and the suite's processes: starts workers. What a sweep decides follows from what the
/// workers it starts here answer, so a sweep over simulated workers decides as one over real ones does.
/// </summary>
internal interface IWorkerPool
{
    /// <summary>The run's clock.</summary>
    TimeProvider Time
    {
        get;
    }

    /// <summary>How long the run's first worker took to start; 0 until one has.</summary>
    double FirstReadyMs
    {
        get;
    }

    /// <summary>Starts a worker, and returns it once it is ready for a run; null when it never got there.</summary>
    Task<IWorker?> StartAsync(WorkerStart start);

    /// <summary>The most memory any test process of the run holds now.</summary>
    long LargestProcessBytes();
}

/// <summary>What a worker is started for, and so what it starts with.</summary>
/// <param name="Why">Why it exists, for the run trace.</param>
internal sealed record WorkerStart(string Why)
{
    /// <summary>How long startup and discovery may take before the worker counts as not started.</summary>
    public const int DefaultReadyTimeoutMs = 120_000;

    /// <summary>Active from the moment the process starts, so whatever the suite's startup and discovery build, they
    /// build under it. Null for none.</summary>
    public int? ActiveMutant
    {
        get; init;
    }

    public int ReadyTimeoutMs
    {
        get; init;
    } = DefaultReadyTimeoutMs;

    /// <summary>A cooperative deadline armed from process start, for a mutant that hangs static initialization; 0 for
    /// none.</summary>
    public int DeadlineMs
    {
        get; init;
    }

    /// <summary>A try ahead of a cold run, which cold admission counts apart.</summary>
    public bool ColdTry
    {
        get; init;
    }

    /// <summary>It may share the lanes' copy of the tests' folder; anything else gets a copy no process has run in.
    /// </summary>
    public bool SharesLaneFolder
    {
        get; init;
    }
}
