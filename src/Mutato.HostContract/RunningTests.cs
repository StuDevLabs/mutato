namespace Mutato.HostContract;

/// <summary>
/// The tests a run has started and not yet finished, for a driver whose framework reports them from its own threads.
/// It names the one test running alone, the fallback for code off the test's execution context, and hands it to
/// <c>publish</c> each time the running set changes: the test, or null when none or several run. It publishes under
/// its lock, so two threads' changes publish in the order they changed the set, and the last value published is the
/// set's own.
/// </summary>
public sealed class RunningTests(Action<string?>? publish)
{
    private readonly Dictionary<string, long> running = new(StringComparer.Ordinal);
    private bool closed;

    /// <summary>A test started at <paramref name="timestamp"/>.</summary>
    public void Start(string uid, long timestamp)
    {
        lock (running)
        {
            running[uid] = timestamp;
            Publish();
        }
    }

    /// <summary>A test reached a terminal state. False for one that never started (or already finished), and then
    /// <paramref name="startedAt"/> is 0.</summary>
    public bool TryFinish(string uid, out long startedAt)
    {
        lock (running)
        {
            if (!running.Remove(uid, out startedAt))
            {
                return false;
            }

            Publish();
            return true;
        }
    }

    /// <summary>The tests running now.</summary>
    public string[] Snapshot()
    {
        lock (running)
        {
            return [.. running.Keys];
        }
    }

    /// <summary>The run is over: publishes null, and nothing after, though a framework thread may still report.</summary>
    public void Close()
    {
        lock (running)
        {
            if (!closed)
            {
                publish?.Invoke(null);
                closed = true;
            }
        }
    }

    // Caller holds the lock.
    private void Publish()
    {
        if (!closed)
        {
            publish?.Invoke(running.Count == 1 ? running.Keys.First() : null);
        }
    }
}
