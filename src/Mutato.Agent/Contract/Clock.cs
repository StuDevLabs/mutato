namespace Mutato.Cli;

/// <summary>Millisecond readings of a <see cref="TimeProvider"/>'s monotonic clock, for code that keeps its
/// deadlines and intervals as plain counts of milliseconds.</summary>
internal static class Clock
{
    /// <summary>Milliseconds on <paramref name="time"/>'s monotonic clock: only the difference between two readings
    /// means anything. Not an extension method: the CLI's dependency test compiles this file beside the built CLI,
    /// and an extension found in both would be ambiguous.</summary>
    public static long NowMs(TimeProvider time) =>
        time.GetElapsedTime(0).Ticks / TimeSpan.TicksPerMillisecond;
}

/// <summary>A <see cref="System.Diagnostics.Stopwatch"/> on a <see cref="TimeProvider"/>'s clock.</summary>
internal sealed class TimeProviderStopwatch(TimeProvider time)
{
    private long startedAt;
    private TimeSpan banked;

    public bool IsRunning
    {
        get; private set;
    }

    public TimeSpan Elapsed => IsRunning ? banked + time.GetElapsedTime(startedAt) : banked;

    public long ElapsedMilliseconds => (long)Elapsed.TotalMilliseconds;

    public static TimeProviderStopwatch StartNew(TimeProvider time)
    {
        var watch = new TimeProviderStopwatch(time);
        watch.Start();
        return watch;
    }

    public void Start()
    {
        if (!IsRunning)
        {
            startedAt = time.GetTimestamp();
            IsRunning = true;
        }
    }

    public void Stop()
    {
        if (IsRunning)
        {
            banked += time.GetElapsedTime(startedAt);
            IsRunning = false;
        }
    }

    public void Reset()
    {
        banked = TimeSpan.Zero;
        IsRunning = false;
    }

    public void Restart()
    {
        banked = TimeSpan.Zero;
        startedAt = time.GetTimestamp();
        IsRunning = true;
    }
}
