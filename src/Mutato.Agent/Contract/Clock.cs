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
