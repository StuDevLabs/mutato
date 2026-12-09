namespace Mutato.Cli.Tracing;

/// <summary>A worker as the trace names it: its number, and a count of the runs it has been sent.</summary>
internal interface ITracedWorker
{
    int TraceId
    {
        get;
    }

    /// <summary>Counts one more run, and returns its place among the worker's runs.</summary>
    int NextRunSequence();
}
