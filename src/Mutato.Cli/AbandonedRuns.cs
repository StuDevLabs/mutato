using System.Globalization;

namespace Mutato.Cli;

/// <summary>
/// A warm run that hangs asleep is abandoned rather than killed with its worker (#534). When the
/// overstay watchdog's cooperative kill doesn't unwind a run, the run is almost always parked on an
/// await that will never complete: a task the mutant never finishes, with nothing on CPU. Killing the
/// worker for it costs a respawn (about 0.5 CPU-s of start-up, about 0.3 s of the lane waiting for it,
/// and a slower first run in the fresh worker). On a host that can leave a run behind, the worker scores
/// the mutant as the same hang instead, gives up on the stuck task, and serves the next mutant.
/// <para>
/// What's left behind is bounded: each abandoned run keeps its heap, and a sync-over-async hang a pool
/// thread too, so a worker is recycled after <see cref="Max"/> of them. A hang that is burning CPU is
/// never abandoned: it would keep burning beside every later run, so it keeps the exit (see
/// <see cref="ThreadCpu"/>). A stuck run that wakes later (a pending delay, a timer) runs on under
/// whichever mutant is active by then; the host reports it, the worker is replaced, and the run it woke
/// in is re-decided in a fresh worker if it was a kill, as a carried exception is.
/// </para>
/// </summary>
internal static class AbandonedRuns
{
    /// <summary>How many runs one worker abandons before the orchestrator replaces it. 0 turns
    /// abandoning off: every hang exits the worker, as before #534.</summary>
    public static int Max
    {
        get;
        internal set; // test seam
    } = ParseMax(Environment.GetEnvironmentVariable("MUTATO_ABANDON_MAX"));

    public const int DefaultMax = 8;

    private static int count;
    private static int wokeFrom;

    /// <summary>Runs this worker has abandoned so far.</summary>
    public static int Count => Volatile.Read(ref count);

    /// <summary>Whether this worker may abandon one more run.</summary>
    public static bool Allowed => Count < Max;

    internal static int ParseMax(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : DefaultMax;

    /// <summary>Record an abandoned run of <paramref name="mutantId"/>. Returns this worker's count, and a
    /// one-shot callback for the host to call if the run wakes.</summary>
    public static (int Count, Action Woke) Abandon(int mutantId)
    {
        var n = Interlocked.Increment(ref count);
        var once = 0;
        return (n, () =>
        {
            if (Interlocked.Exchange(ref once, 1) == 0)
            {
                Interlocked.CompareExchange(ref wokeFrom, mutantId, 0);
            }
        });
    }

    /// <summary>The mutant whose abandoned run woke since the last call, or 0; and clears it.</summary>
    public static int TakeWoke() => Interlocked.Exchange(ref wokeFrom, 0);

    /// <summary>Reads this process's threads for the spin probe. Test seam: a test process runs other tests'
    /// threads beside the run under test.</summary>
    internal static Func<Dictionary<int, long>?> ReadThreads
    {
        get; set;
    } = () => ThreadCpu.Read();

    /// <summary>Test seam: forget this process's abandons.</summary>
    internal static void Reset()
    {
        Volatile.Write(ref count, 0);
        Volatile.Write(ref wokeFrom, 0);
    }
}

/// <summary>
/// Whether a stuck run is spinning: the CPU each of this process's threads used across a short window,
/// from the kernel's per-thread accounting (<c>/proc/self/task/*/schedstat</c>, whose first field is the
/// thread's on-CPU time in ns). On the E534 autopsies one thread on CPU for 60 ms of 300 split the
/// spinners (18 of 29 hangs on Shouldly) from the sleepers (every one of Kevlar's 160) with nothing
/// in between.
/// </summary>
internal static class ThreadCpu
{
    /// <summary>The window the spin probe measures.</summary>
    public const int WindowMs = 300;

    /// <summary>One thread on CPU this long within <see cref="WindowMs"/> is a spin.</summary>
    public const long SpinNs = 60_000_000;

    /// <summary>Each thread's on-CPU ns, or null where the kernel doesn't say (not Linux).</summary>
    public static Dictionary<int, long>? Read(string taskDir = "/proc/self/task")
    {
        string[] tids;
        try
        {
            tids = Directory.GetDirectories(taskDir);
        }
        catch
        {
            return null;
        }

        var threads = new Dictionary<int, long>(tids.Length);
        foreach (var dir in tids)
        {
            try
            {
                var text = File.ReadAllText(Path.Combine(dir, "schedstat"));
                var end = text.IndexOf(' ');
                if (int.TryParse(Path.GetFileName(dir), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tid)
                    && long.TryParse(end < 0 ? text : text[..end], NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out var ns))
                {
                    threads[tid] = ns;
                }
            }
            catch
            {
                // A thread that ended between the listing and the read.
            }
        }

        return threads.Count == 0 ? null : threads;
    }

    /// <summary>The most CPU any one thread used between the two readings. A thread born in between
    /// counts from zero.</summary>
    public static long BusiestNs(IReadOnlyDictionary<int, long> before, IReadOnlyDictionary<int, long> after)
    {
        long busiest = 0;
        foreach (var (tid, ns) in after)
        {
            busiest = Math.Max(busiest, ns - before.GetValueOrDefault(tid));
        }

        return busiest;
    }
}
