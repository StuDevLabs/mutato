namespace Mutato.Cli;

/// <summary>
/// Ctrl-C = graceful abort. The first press cancels the run's CancellationToken —
/// phases stop scheduling new work, in-flight mutants finish (they are budget-bounded
/// to seconds), and the run reports the partial results it has (exit code 130). The
/// second press falls through to the default kill.
///
/// Two delivery paths feed the same token: Console.CancelKeyPress (plain mode, and
/// live mode when the terminal input layer re-publishes the signal), and
/// <see cref="RequestAbort"/> for the live dashboard's raw key stream — raw mode can
/// swallow the SIGINT, so the Ctrl-C arrives as a key event instead of a signal.
/// </summary>
public sealed class AbortSignal : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly ConsoleCancelEventHandler _handler;
    private int _presses;

    public AbortSignal()
    {
        _handler = (_, e) =>
        {
            if (Interlocked.Increment(ref _presses) == 1)
            {
                e.Cancel = true;   // keep the process alive; the run winds down cooperatively
                _cts.Cancel();
            }
            else
            {
                // e.Cancel stays false -> default termination, which is a signal death: no
                // ProcessExit, no unwinding — nothing else can give the cursor back.
                CursorGuard.RestoreNow();
            }
        };
        Console.CancelKeyPress += _handler;
    }

    public CancellationToken Token => _cts.Token;
    public bool Aborted => _cts.IsCancellationRequested;

    /// <summary>Abort delivered as a key event (live dashboard) instead of a signal.</summary>
    public void RequestAbort()
    {
        if (Interlocked.Increment(ref _presses) == 1)
        {
            _cts.Cancel();
        }
        else
        {
            Environment.Exit(130);   // second Ctrl-C: the user wants OUT, now
        }
    }

    public void Dispose()
    {
        Console.CancelKeyPress -= _handler;
        _cts.Dispose();
    }
}
