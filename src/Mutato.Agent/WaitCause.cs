using System.Globalization;
using System.Reflection;

namespace Mutato.Cli;

/// <summary>
/// The wait-cause spike's sampler, behind <see cref="EnvKnobs.WaitCause"/>: while a mutant runs, the worker logs, every
/// <see cref="WorkerProtocol.TicksMs"/> and at each moment a run is cut short, whether anything in the process is
/// still moving. A run the mutant parked forever has nothing moving; a run that is only slow on a busy box still
/// burns CPU, waits for a CPU (run-queue delay), runs woven code, or resumes guarded waits.
/// <para>Log lines, tab-separated, one file per worker process under <see cref="EnvKnobs.WaitCauseLog"/>:
/// <c>B mutant seq utc</c> as a run begins; <c>S mutant seq kind ms cpuNs runqNs threads threadsRan ticks calls parks
/// ends resumes sinceResumeMs running reached fired costUs</c> for each sample (kind <c>t</c> on the beat, <c>c</c> as the
/// run's budget fires, <c>o</c> as a test overstays, <c>x</c> just before the overstay exit); and
/// <c>E mutant seq ms passed failed cancelled guardKill</c> at its end. Counters are cumulative for the process.</para>
/// </summary>
internal static class WaitCause
{
    private static readonly string? Setting = EnvKnobs.WaitCause.Value;
    private static readonly string? Dir = EnvKnobs.WaitCauseLog.Value is { Length: > 0 } d ? d : null;

    /// <summary>Sampling is on: the knob is set and names a folder for the logs.</summary>
    public static readonly bool On = Setting is { Length: > 0 } and not "0" && Dir is not null;

    // The system clock, whose timestamps are the runtime's Stopwatch ones the resume time is kept in.
    private static readonly TimeProvider Time = TimeProvider.System;
    private static readonly object gate = new();
    private static StreamWriter? log;
    private static int seq;
    private static long runStartTs;
    private static readonly Dictionary<int, long> lastCpu = new();

    /// <summary>The run's own budget source, whose CancelAfter timer is mutato's, not the suite's.</summary>
    public static object? RunSource;

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
        | BindingFlags.NonPublic;
    private static readonly Type? TimerQueueType = typeof(object).Assembly.GetType("System.Threading.TimerQueue");
    private static readonly Type? TimerType = typeof(object).Assembly.GetType("System.Threading.TimerQueueTimer");

    private static void Log(string line)
    {
        lock (gate)
        {
            try
            {
                log ??= new StreamWriter(
                    new FileStream(Path.Combine(Dir!, $"wait-{Environment.ProcessId}.tsv"), FileMode.Append,
                        FileAccess.Write, FileShare.ReadWrite),
                    WorkerProtocol.Utf8)
                { AutoFlush = true };
                log.WriteLine(line);
            }
            catch (IOException) { }
        }
    }

    /// <summary>A mutant's run begins.</summary>
    public static void Begin(int mutantId)
    {
        if (!On || mutantId == 0)
        {
            return;
        }

        MutantContext.WaitCauseOn = true;
        lock (gate)
        {
            seq++;
            runStartTs = Time.GetTimestamp();
        }

        Log(string.Create(CultureInfo.InvariantCulture, $"B\t{mutantId}\t{seq}\t{Time.GetUtcNow():O}"));
    }

    /// <summary>One sample of what is moving, of <paramref name="kind"/> (see the class doc), with
    /// <paramref name="running"/> tests running.</summary>
    public static void Sample(int mutantId, char kind, int running)
    {
        if (!On || mutantId == 0)
        {
            return;
        }

        var began = Time.GetTimestamp();
        long cpu = 0, runq = 0;
        int threads = 0, ran = 0;
        lock (gate)
        {
            try
            {
                foreach (var task in Directory.EnumerateDirectories("/proc/self/task"))
                {
                    string text;
                    try
                    {
                        text = File.ReadAllText(Path.Combine(task, "schedstat"));
                    }
                    catch (IOException)
                    {
                        continue; // the thread exited
                    }
                    catch (UnauthorizedAccessException)
                    {
                        continue;
                    }

                    var parts = text.Split(' ');
                    if (parts.Length < 2 || !long.TryParse(parts[0], out var c) || !long.TryParse(parts[1], out var q)
                        || !int.TryParse(Path.GetFileName(task), out var tid))
                    {
                        continue;
                    }

                    threads++;
                    cpu += c;
                    runq += q;
                    if (!lastCpu.TryGetValue(tid, out var before) || before != c)
                    {
                        ran++;
                    }

                    lastCpu[tid] = c;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        MutantContext.WaitCauseRead(out var calls, out var parks, out var ends, out var resumes, out var lastResume);
        var now = Time.GetTimestamp();
        var ms = (long)Time.GetElapsedTime(Volatile.Read(ref runStartTs), now).TotalMilliseconds;
        var sinceResume = lastResume == 0 ? -1 : (long)Time.GetElapsedTime(lastResume, now).TotalMilliseconds;
        if (kind != 't')
        {
            Threads(mutantId, kind);
            Timers(mutantId, kind);
        }

        Log(string.Create(CultureInfo.InvariantCulture,
            $"S\t{mutantId}\t{seq}\t{kind}\t{ms}\t{cpu}\t{runq}\t{threads}\t{ran}\t{MutantContext.MutantTicks}\t{calls}\t{parks}\t{ends}\t{resumes}\t{sinceResume}\t{running}\t{(MutantContext.ActiveReached ? 1 : 0)}\t{MutantContext.GuardFiredCount}\t{(long)Time.GetElapsedTime(began).TotalMicroseconds}"));
    }

    // x86-64 syscall numbers a blocked .NET thread sits in.
    private const int SysPoll = 7, SysNanosleep = 35, SysFutex = 202, SysEpollWait = 232, SysClockNanosleep = 230, SysEpollPwait = 281;

    /// <summary>What each thread is blocked in at a kill moment, one <c>T</c> line per thread:
    /// <c>T mutant seq kind tid comm state syscall op timeoutMs</c>. <c>timeoutMs</c> is how long until the wait ends
    /// by itself (absolute timeouts, read back against the clock) or the wait's whole length (relative ones), -1 for a
    /// wait with no timeout, and -2 when not known (not blocked, or a call not decoded).</summary>
    private static void Threads(int mutantId, char kind)
    {
        var lines = new List<string>();
        try
        {
            using var mem = File.OpenHandle("/proc/self/mem", FileMode.Open, FileAccess.Read);
            foreach (var task in Directory.EnumerateDirectories("/proc/self/task"))
            {
                try
                {
                    var tid = Path.GetFileName(task);
                    var comm = File.ReadAllText(Path.Combine(task, "comm")).Trim().Replace(' ', '_');
                    var stat = File.ReadAllText(Path.Combine(task, "stat"));
                    var state = stat[(stat.LastIndexOf(')') + 2)..][0];
                    var sc = File.ReadAllText(Path.Combine(task, "syscall")).Trim().Split(' ');
                    int nr = -1;
                    long op = -1, timeout = -2;
                    if (sc.Length >= 7 && int.TryParse(sc[0], out nr))
                    {
                        var a = sc.Skip(1).Take(6).Select(x => (long)Convert.ToUInt64(x, 16)).ToArray();
                        (op, timeout) = Decode(mem, nr, a);
                    }

                    lines.Add(string.Create(CultureInfo.InvariantCulture,
                        $"T\t{mutantId}\t{seq}\t{kind}\t{tid}\t{comm}\t{state}\t{nr}\t{op}\t{timeout}"));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (FormatException) { }
                catch (OverflowException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        foreach (var l in lines)
        {
            Log(l);
        }
    }

    private static (long Op, long TimeoutMs) Decode(Microsoft.Win32.SafeHandles.SafeFileHandle mem, int nr, long[] a)
    {
        switch (nr)
        {
            case SysFutex:
            {
                var op = a[1] & 127;
                if (op is not (0 or 9)) // FUTEX_WAIT, FUTEX_WAIT_BITSET
                {
                    return (a[1], -2);
                }

                if (a[3] == 0)
                {
                    return (a[1], -1);
                }

                return (a[1], ReadTimespec(mem, a[3]) is { } ns
                    ? op == 0 ? ns / 1_000_000 : Remaining(ns, realtime: (a[1] & 256) != 0)
                    : -2);
            }
            case SysNanosleep:
                return (0, ReadTimespec(mem, a[0]) is { } rel ? rel / 1_000_000 : -2);
            case SysClockNanosleep:
                return (a[1], ReadTimespec(mem, a[2]) is { } ns2
                    ? (a[1] & 1) != 0 ? Remaining(ns2, realtime: a[0] == 0) : ns2 / 1_000_000
                    : -2);
            case SysEpollWait:
            case SysEpollPwait:
                return (0, (int)a[3] < 0 ? -1 : (int)a[3]);
            case SysPoll:
                return (0, (int)a[2] < 0 ? -1 : (int)a[2]);
            default:
                return (-1, -2);
        }
    }

    private static long? ReadTimespec(Microsoft.Win32.SafeHandles.SafeFileHandle mem, long ptr)
    {
        Span<byte> b = stackalloc byte[16];
        try
        {
            if (RandomAccess.Read(mem, b, ptr) != 16)
            {
                return null;
            }
        }
        catch (IOException)
        {
            return null;
        }

        var sec = BitConverter.ToInt64(b[..8]);
        var nsec = BitConverter.ToInt64(b[8..]);
        return sec * 1_000_000_000 + nsec;
    }

    // An absolute timeout's distance from now: CLOCK_MONOTONIC (the Stopwatch's clock) or CLOCK_REALTIME.
    private static long Remaining(long ns, bool realtime)
    {
        var now = realtime
            ? Time.GetUtcNow().ToUnixTimeMilliseconds() * 1_000_000
            : (long)(Time.GetTimestamp() * (1_000_000_000.0 / Time.TimestampFrequency));
        return (ns - now) / 1_000_000;
    }

    /// <summary>Every timer pending in the process at a kill moment, one <c>M</c> line each:
    /// <c>M mutant seq kind dueInMs periodMs callback stateType awaitedBy ours</c>. A run parked on a timer will move
    /// again when it fires, whatever the load; <c>ours</c> marks mutato's own budget timers (1), which say nothing
    /// about the suite. <c>awaitedBy</c> names what waits on a delay's task (its continuation's type).</summary>
    private static void Timers(int mutantId, char kind)
    {
        if (TimerQueueType is null || TimerType is null)
        {
            Log($"M\t{mutantId}\t{seq}\t{kind}\terror\tno-timer-queue");
            return;
        }

        var lines = new List<string>();
        try
        {
            var instances = (Array?)TimerQueueType.GetProperty("Instances", Any)?.GetValue(null);
            var shortF = TimerQueueType.GetField("_shortTimers", Any);
            var longF = TimerQueueType.GetField("_longTimers", Any);
            var nextF = TimerType.GetField("_next", Any);
            var startF = TimerType.GetField("_startTicks", Any);
            var dueF = TimerType.GetField("_dueTime", Any);
            var periodF = TimerType.GetField("_period", Any);
            var cbF = TimerType.GetField("_timerCallback", Any);
            var stateF = TimerType.GetField("_state", Any);
            if (instances is null || shortF is null || longF is null || nextF is null || startF is null || dueF is null
                || periodF is null || cbF is null || stateF is null)
            {
                Log($"M\t{mutantId}\t{seq}\t{kind}\terror\tfields");
                return;
            }

            var deadline = MutantContext.WaitCauseDeadlineSource;
            // The queue's own tick count, the clock its timers' start ticks are on.
            if (TimerQueueType.GetProperty("TickCount64", Any)?.GetValue(null) is not long now)
            {
                Log($"M\t{mutantId}\t{seq}\t{kind}\terror\tticks");
                return;
            }

            foreach (var q in instances)
            {
                if (q is null)
                {
                    continue;
                }

                foreach (var head in new[] { shortF.GetValue(q), longF.GetValue(q) })
                {
                    var n = 0;
                    for (var t = head; t is not null && n < 10_000; t = nextF.GetValue(t), n++)
                    {
                        var due = (uint)dueF.GetValue(t)!;
                        if (due == uint.MaxValue)
                        {
                            continue; // not scheduled
                        }

                        var dueIn = (long)startF.GetValue(t)! + due - now;
                        var period = (uint)periodF.GetValue(t)!;
                        var cb = cbF.GetValue(t) as Delegate;
                        var state = stateF.GetValue(t);
                        var ours = ReferenceEquals(state, RunSource) || ReferenceEquals(state, deadline) ? 1 : 0;
                        lines.Add(string.Create(CultureInfo.InvariantCulture,
                            $"M\t{mutantId}\t{seq}\t{kind}\t{dueIn}\t{(period == uint.MaxValue ? -1 : period)}\t{Name(cb?.Method.DeclaringType)}.{cb?.Method.Name}\t{Name(state?.GetType())}\t{AwaitedBy(state)}\t{ours}"));
                    }
                }
            }
        }
        catch (Exception e) when (e is TargetException or FieldAccessException or InvalidCastException
            or NullReferenceException or MemberAccessException)
        {
            lines.Add($"M\t{mutantId}\t{seq}\t{kind}\terror\t{e.GetType().Name}");
        }

        foreach (var l in lines)
        {
            Log(l);
        }
    }

    private static string Name(Type? t) => t is null
        ? "-"
        : (t.FullName ?? t.Name).Replace('\t', ' ').Replace(' ', '_');

    // What waits on a delay's task: the type of the task's continuation, an async method's state machine box
    // (named by its state machine) or a list of them, so a delay the suite's test awaits can be told from one the
    // target or a framework does.
    private static string AwaitedBy(object? state)
    {
        if (state is not Task task)
        {
            return "-";
        }

        var cont = typeof(Task).GetField("m_continuationObject", Any)?.GetValue(task);
        if (cont is System.Collections.IList list)
        {
            cont = list.Count > 0 ? list[0] : null;
        }

        if (cont is null)
        {
            return "none";
        }

        var ct = cont.GetType();
        if (ct.IsGenericType && ct.GetGenericArguments() is { Length: > 0 } args)
        {
            return Name(args[^1]);
        }

        // A continuation wrapper (an awaiter's Action): name the method it runs.
        if (cont is Delegate d)
        {
            return Name(d.Target?.GetType() ?? d.Method.DeclaringType) + "." + d.Method.Name;
        }

        return Name(ct);
    }

    /// <summary>A mutant's run ended, and how.</summary>
    public static void End(int mutantId, int passed, int failed, bool cancelled, bool guardKill)
    {
        if (!On || mutantId == 0)
        {
            return;
        }

        var ms = (long)Time.GetElapsedTime(Volatile.Read(ref runStartTs)).TotalMilliseconds;
        Log(string.Create(CultureInfo.InvariantCulture,
            $"E\t{mutantId}\t{seq}\t{ms}\t{passed}\t{failed}\t{(cancelled ? 1 : 0)}\t{(guardKill ? 1 : 0)}"));
    }
}
