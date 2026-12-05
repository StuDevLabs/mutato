namespace Mutato.Cli;

/// <summary>The odometer of the assembly names the worker's process could not bind (#298, #334): a process-wide
/// <c>AssemblyResolve</c> handler that resolves nothing and counts. It answers nothing because the process is the
/// suite's own, whose trusted assemblies and deps.json already bind everything the suite ships; a name that misses is
/// missing for the suite as well. The count stays because a miss that RECURS is how #298 showed (a failed bind is never
/// cached as an answer, and each attempt pinned a fresh exception), whatever the cause.</summary>
internal static class BindMissOdometer
{
    /// <summary>Unresolved <c>AssemblyResolve</c> raises over this worker's whole life — see the
    /// handler below, and <c>WarmHostLoop.Stats</c>, which reports it as the <c>binds</c> column.</summary>
    private static int unresolvedBinds;

    internal static int UnresolvedBinds => Volatile.Read(ref unresolvedBinds);

    /// <summary>How many times ONE assembly name may come back unresolved before this worker
    /// says so out loud. Not a tuned number and not a self-scaling one — the evidence base is two
    /// points, 0 and 10,000 (#302's fixture), which is not enough to calibrate anything against.
    /// It is deliberately far above CI's own <c>&lt; 5</c>: that assertion is calibrated on a
    /// fixture we control, whereas this fires on unknown projects with their own resolvers, and
    /// crying wolf on a target whose ordinary discovery misses a dozen times would retire the
    /// signal on the first run that mattered. See the field-signal section of
    /// <c>docs/WARM-HOST-DRIFT.md</c>.</summary>
    internal const int RecurringMissThreshold = 100;

    /// <summary>Per-NAME miss counts. The name is what matters, not the total: the total counts
    /// the ordinary misses discovery fires before the host ALC has loaded the test closure, so its
    /// healthy floor is a property of the target and no threshold on it means the same thing twice.
    /// A miss that RECURS on one name is the pathology itself (#298), and it is also the number
    /// <c>RerunDriftGuardTests.WorstRepeatedMiss</c> asserts — so what a user is shown and what CI
    /// asserts are one measurement. Keyed on the full display name, as the guard's trace is.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> missesByName = new();

    /// <summary>The worst repeated miss so far — <c>WarmHostLoop.Stats</c>'s <c>missrepeat</c>
    /// column, beside <c>binds</c>.</summary>
    internal static int WorstRepeatedMiss => missesByName.IsEmpty ? 0 : missesByName.Values.Max();

    // The push channel. The odometer is installed BEFORE WarmHostLoop.Preamble hands stdout to
    // the protocol, so a crossing can happen with nowhere to write: hold the line and flush it on
    // attach. A QUEUE rather than a slot, because AssemblyResolve fires on whatever thread touched
    // the type and two names can cross together — a single slot lets the second writer overwrite
    // the first before either flushes, which silently drops a worker or reports the wrong worst
    // count. Written to under `lock (writer)`, the same discipline WorkerProtocol.Heartbeat uses.
    private static TextWriter? ipc;
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> pendingNotices = new();

    /// <summary>Hand the worker's IPC channel to the odometer, flushing anything it
    /// wanted to say before the channel existed. Called by <c>WarmHostLoop.Preamble</c>.</summary>
    internal static void AttachIpc(TextWriter writer)
    {
        Volatile.Write(ref ipc, writer);
        FlushNotices(writer);
    }

    // Drain under the lock so the lines keep their order and none is left behind: a notice
    // enqueued after this drain belongs to the enqueuer, which flushes it in turn.
    private static void FlushNotices(TextWriter writer)
    {
        lock (writer)
        {
            while (pendingNotices.TryDequeue(out var line))
            {
                writer.WriteLine(line);
            }
        }
    }

    /// <summary>The threshold itself, then each further power of ten — 100, 1,000, 10,000. A
    /// bounded handful of lines per worker, and the reason the run's worst count means something:
    /// announcing only on the first crossing would make every report read exactly
    /// <see cref="RecurringMissThreshold"/>.</summary>
    private static bool IsAnnouncePoint(int repeats)
    {
        for (long mark = RecurringMissThreshold; mark <= repeats; mark *= 10)
        {
            if (mark == repeats)
            {
                return true;
            }
        }

        return false;
    }

    private static void Announce(string line)
    {
        pendingNotices.Enqueue(line);
        if (Volatile.Read(ref ipc) is { } writer)
        {
            FlushNotices(writer);
        }
    }

    private static string? bindTrace;

    /// <summary>Install the handler.</summary>
    public static void Install()
    {
        // MUTATO_BIND_TRACE=<path>: the investigation hatch for the #298 class, off unless set. Every raise of the
        // handler appends a line, so a recurring miss is visible by eye.
        bindTrace = EnvKnobs.BindTrace.Value;
        AppDomain.CurrentDomain.AssemblyResolve += Miss;
    }

    // The process-wide last chance, raised for a name nothing else bound. A miss is not by itself a bug (a suite or its
    // framework may probe for an optional assembly), but a miss that RECURS is: nothing memoizes it, so every
    // reflection touch re-fails, and the runtime pins a fresh FileLoadException per attempt (#298). The total is read
    // through STATS, which the orchestrator never sends: diagnostic only. The PER-NAME count is the field signal
    // (#323/#334): once one name has recurred past the threshold, tell the run, unprompted, and again at each further
    // power of ten so the number the user sees is the size of the leak and not the size of the threshold. Report
    // only: the drift watch owns recycle.
    private static System.Reflection.Assembly? Miss(object? sender, ResolveEventArgs e)
    {
        if (bindTrace is { Length: > 0 })
        {
            try
            {
                File.AppendAllText(bindTrace, $"{e.Name} -> MISS\n");
            }
            catch { }
        }

        Interlocked.Increment(ref unresolvedBinds);
        var repeats = missesByName.AddOrUpdate(e.Name, 1, static (_, n) => n + 1);
        if (repeats >= RecurringMissThreshold && IsAnnouncePoint(repeats))
        {
            Announce(WorkerProtocol.FormatBind(repeats, e.Name));
        }

        return null;
    }
}
