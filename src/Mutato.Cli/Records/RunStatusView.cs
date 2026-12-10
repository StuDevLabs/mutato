namespace Mutato.Cli.Records;

/// <summary>A run's status as <c>mutato status --json</c> prints it: the run state, as it stands, with where to find
/// the rest, and the end of the log when the run failed (usually the error).</summary>
internal sealed record RunStatusView
{
    public required RunStatus Run
    {
        get; init;
    }
    public required bool Running
    {
        get; init;
    }
    public required string RunDir
    {
        get; init;
    }
    public required string Log
    {
        get; init;
    }
    public IReadOnlyList<string>? LogTail
    {
        get; init;
    }
    /// <summary>For a recheck: each mutant it was for, as the earlier run saw it and as this one does.</summary>
    public IReadOnlyList<RecheckItem>? Recheck
    {
        get; init;
    }

    public static RunStatusView Of(string runDir, RunStatus status, TimeProvider time)
    {
        var live = RunStore.Live(status, time);
        return new RunStatusView
        {
            Run = live,
            Running = !RunPhase.IsFinal(live.Phase),
            RunDir = runDir,
            Log = RunStore.LogPath(runDir),
            LogTail = live.Phase == RunPhase.Failed ? RunStore.LogTail(runDir) : null,
            Recheck = MutantQueries.RecheckItems(runDir, live),
        };
    }
}
