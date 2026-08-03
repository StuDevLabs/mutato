using XenoAtom.Terminal;

namespace Mutato.Cli;

/// <summary>
/// Hides the terminal cursor while a live region owns the screen. The inline live host
/// re-parks the cursor at the region's first cell after every frame, so without this a
/// solid block sits over the first character of the header for the whole render
/// ("▉otnet-mutato"). (The README demo still shows that block: the SVG-capable VHS fork
/// paints its own cursor overlay from the tracked position and ignores DECTCEM, so the
/// recording can't pick this fix up until the recorder honours hide/show.)
///
/// The hide itself is <see cref="Terminal.HideCursor"/> — the library's DECTCEM scope,
/// which no-ops (an empty scope, zero bytes written) when output is redirected or the
/// terminal lacks cursor visibility, so plain/piped output stays byte-stable by
/// construction — and restores the previous state on dispose. Callers dispose the scope
/// when their live loop ends, which covers the normal exit, the Ctrl-C graceful abort
/// (the run winds down through the same StopAsync/Dispose joins) and the early-exit
/// error paths (RunUi.StopAsync / BuildProgress.Dispose stop the live task before
/// anything else prints).
///
/// What the scope cannot cover is dying while the region is still live: the second
/// Ctrl-C either calls <see cref="Environment.Exit"/> (AbortSignal.RequestAbort, exit
/// 130) — which never unwinds the live task's stack but does raise ProcessExit — or,
/// signal-delivered, terminates the process straight from the CancelKeyPress handler
/// with no managed exit at all (verified: the run dies of SIGINT with the hide as the
/// last cursor byte written). A tool that leaves the user's cursor invisible is worse
/// than the artifact being fixed, so the first real hide installs a ProcessExit backstop
/// and AbortSignal calls <see cref="RestoreNow"/> on its kill paths before letting the
/// process die. Both re-show iff a hide is still outstanding, with the raw show
/// sequence: by then the library's own lifetime hook may already have disposed the
/// terminal backend, so going through the API again is exactly the call that can no
/// longer be trusted — and the restore only ever arms after HideCursor proved the
/// terminal interactive and ANSI-capable.
/// </summary>
internal static class CursorGuard
{
    private static int _outstanding;
    private static int _exitHooked;

    public static IDisposable Hide()
    {
        var scope = Terminal.HideCursor();
        if (!scope.IsEmpty)
        {
            Interlocked.Increment(ref _outstanding);
            if (Interlocked.Exchange(ref _exitHooked, 1) == 0)
            {
                AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreNow();
            }
        }

        return new Restorer(scope);
    }

    /// <summary>Re-show the cursor if a hide is still outstanding — for exit paths that
    /// will never dispose the scope. Idempotent and a no-op when nothing is hidden, so
    /// callers need not know whether a live region is up.</summary>
    public static void RestoreNow()
    {
        if (Volatile.Read(ref _outstanding) > 0)
        {
            try
            {
                Console.Out.Write("\e[?25h");   // DECTCEM show
                Console.Out.Flush();
            }
            catch (IOException) { /* nothing left to restore on */ }
        }
    }

    private sealed class Restorer(TerminalScope scope) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                if (!scope.IsEmpty)
                {
                    Interlocked.Decrement(ref _outstanding);
                }

                scope.Dispose();
            }
        }
    }
}
