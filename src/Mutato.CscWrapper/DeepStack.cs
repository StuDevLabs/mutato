using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;

/// <summary>
/// Roslyn's tree visitors recurse once per nesting level and throw <see cref="InsufficientExecutionStackException"/>
/// near the end of the stack. A pool thread gets 1.5 MB on macOS and Windows, which an expression about a thousand
/// levels deep uses up. Such work runs again on a thread with room for it.
/// </summary>
static class DeepStack
{
    // Reserved, not committed: only the pages the recursion touches cost memory.
    const int StackBytes = 64 * 1024 * 1024;

    /// <summary>Whether this platform can start a thread: the docs site's playground, in a browser, can't.</summary>
    [UnsupportedOSPlatformGuard("browser")]
    public static bool Available => !OperatingSystem.IsBrowser();

    /// <summary>Runs <paramref name="work"/> here, and once more on a deep stack if it runs out of this one.</summary>
    public static void RunIfNeeded(Action work)
    {
        if (!Available)
        {
            work();
            return;
        }

        try
        {
            work();
        }
        catch (InsufficientExecutionStackException)
        {
            Run(work);
        }
    }

    /// <summary>Runs <paramref name="work"/> on a deep stack and waits for it; what it throws is thrown here.</summary>
    [UnsupportedOSPlatform("browser")]
    public static void Run(Action work)
    {
        ExceptionDispatchInfo? thrown = null;
        var thread = new Thread(() =>
        {
            try
            {
                work();
            }
            catch (Exception e)
            {
                thrown = ExceptionDispatchInfo.Capture(e);
            }
        }, StackBytes);
        thread.Start();
        thread.Join();
        thrown?.Throw();
    }
}
