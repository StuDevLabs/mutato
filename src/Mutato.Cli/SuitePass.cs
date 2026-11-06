using System.Collections.Concurrent;

namespace Mutato.Cli;

/// <summary>How long a whole-suite pass may go without a test finishing before it counts as hung.
/// The first pass has nothing to go on, so it gets the ceiling. The second has just watched the same
/// suite run: no gap between two tests can have been longer than that pass's wall, slowest test
/// included, so a few times that wall is ample.</summary>
internal static class SuiteSilence
{
    public static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(300);
    public static readonly TimeSpan Floor = TimeSpan.FromSeconds(60);
    private const int WallsAllowed = 3;

    // Fault injection for the hung-test E2E tests, in the MUTATO_INJECT_* family: never set by a real
    // run, and the only way to reach these paths without waiting out the real limits.
    private static readonly TimeSpan? Injected =
        int.TryParse(Environment.GetEnvironmentVariable("MUTATO_INJECT_SILENCE_MS"), out var ms) && ms > 0
            ? TimeSpan.FromMilliseconds(ms)
            : null;

    public static TimeSpan FirstPass => Injected ?? Ceiling;

    public static TimeSpan SecondPass(TimeSpan firstPassWall) => Injected ?? Scale(firstPassWall);

    internal static TimeSpan Scale(TimeSpan firstPassWall)
    {
        var scaled = firstPassWall * WallsAllowed;
        return scaled < Floor ? Floor : scaled > Ceiling ? Ceiling : scaled;
    }

    /// <summary>The hang, as a clause for a console line: how long, and which tests were left.</summary>
    public static string Describe(TimeSpan limit, RunningNotice? running) =>
        $"no test finished for {limit.TotalSeconds:F0}s"
        + (running is { Total: > 0 } r
            ? $"; still running: {string.Join(", ", r.Names)}"
              + (r.Total > r.Names.Count ? $" and {r.Total - r.Names.Count} more" : "")
            : "");
}

/// <summary>How a whole-suite pass ended, from the reader's side. <see cref="Reply"/> is null both when
/// the worker hung (<see cref="Hung"/>) and when it died: those need different messages, and only the
/// hung worker is still alive and has to be killed. <see cref="Running"/> is the worker's last word on
/// which tests were in flight.</summary>
internal readonly record struct SuitePassEnd<T>(T? Reply, bool Hung, RunningNotice? Running) where T : struct;

internal static class SuitePassReader
{
    /// <summary>Read one COVER or RECHECK pass to its reply. Only a <c>PRG</c> line, meaning a test
    /// finished, re-arms the silence limit. Anything else is not evidence of progress: on MTP something
    /// in the test framework writes "running... | active: X" to this same pipe every 30 s for as long
    /// as a test hangs (#492), and a reader that re-armed on it could wait forever.</summary>
    public static async Task<SuitePassEnd<T>> ReadAsync<T>(
        TextReader stdout,
        Func<string, T?> parseReply,
        TimeSpan silence,
        Action<int>? onProgress = null,
        Action<QuirkNotice>? onQuirk = null,
        Action<BindNotice>? onBind = null,
        Action<string>? observe = null) where T : struct
    {
        var lastProgress = Environment.TickCount64;
        var limitMs = (long)silence.TotalMilliseconds;
        RunningNotice? running = null;
        while (true)
        {
            var left = lastProgress + limitMs - Environment.TickCount64;
            if (left <= 0)
            {
                return new SuitePassEnd<T>(null, Hung: true, running);
            }

            string? line;
            try
            {
                line = await stdout.ReadLineAsync().WaitAsync(TimeSpan.FromMilliseconds(left));
            }
            catch (TimeoutException)
            {
                return new SuitePassEnd<T>(null, Hung: true, running);
            }

            if (line is null)
            {
                return new SuitePassEnd<T>(null, Hung: false, running);
            }

            if (parseReply(line) is { } reply)
            {
                return new SuitePassEnd<T>(reply, Hung: false, running);
            }

            observe?.Invoke(line);
            if (line.StartsWith("PRG ", StringComparison.Ordinal) && int.TryParse(line.AsSpan(4), out var done))
            {
                lastProgress = Environment.TickCount64;
                onProgress?.Invoke(done);
            }
            else if (RunningNotice.Parse(line) is { } notice)
            {
                running = notice;
            }
            else if (QuirkNotice.Parse(line) is { } quirk)
            {
                onQuirk?.Invoke(quirk);
            }
            else if (onBind is not null && BindNotice.Parse(line) is { } bind)
            {
                onBind(bind);
            }
        }
    }
}

/// <summary>The worker's half of naming a hung test. A worker in a hung pass can't answer a question,
/// because its command loop is waiting on that pass, so it says what is in flight unprompted, as soon
/// as tests stop finishing. Silent while a suite is moving, and at most one line per change of the
/// in-flight set while it isn't. Works off the case lifecycle every host reports.</summary>
internal sealed class RunningReporter : IDisposable
{
    public const int StallMs = 1000;

    private readonly TextWriter ipc;
    private readonly ConcurrentDictionary<string, (long StartedMs, string Name)> inflight = new();
    private readonly object tickLock = new();
    private readonly Timer? timer;
    private bool disposed;
    private long lastFinished = Environment.TickCount64;
    // Starts as "nothing running", so an idle start says nothing until a test is actually in flight.
    private string lastSent = RunningNotice.Format([]);

    public RunningReporter(TextWriter ipc, bool startTimer = true)
    {
        this.ipc = ipc;
        if (startTimer)
        {
            timer = new Timer(_ => Tick(Environment.TickCount64), null, StallMs, StallMs);
        }
    }

    public void Started(string uid, string name) => inflight[uid] = (Environment.TickCount64, name);

    public void Finished(string uid)
    {
        inflight.TryRemove(uid, out _);
        Interlocked.Exchange(ref lastFinished, Environment.TickCount64);
    }

    internal void Tick(long nowMs)
    {
        if (nowMs - Interlocked.Read(ref lastFinished) < StallMs)
        {
            return;
        }

        lock (tickLock)
        {
            if (disposed)
            {
                return;
            }

            var line = RunningNotice.Format(inflight.Values.OrderBy(c => c.StartedMs).Select(c => c.Name).ToList());
            if (line != lastSent)
            {
                lastSent = line;
                ipc.WriteLine(line);
            }
        }
    }

    /// <summary>Nothing is written once this returns. Timer.Dispose alone doesn't promise that: a tick
    /// already queued would still run, and a RUNNING line written after COVERED would be read as news
    /// about the second pass.</summary>
    public void Dispose()
    {
        lock (tickLock)
        {
            disposed = true;
        }

        timer?.Dispose();
    }
}
