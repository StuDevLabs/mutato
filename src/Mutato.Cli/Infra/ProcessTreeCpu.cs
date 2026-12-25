using System.Buffers.Text;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Mutato.Cli.Infra;

/// <summary>
/// CPU time used by a process and its descendants. <see cref="Process.TotalProcessorTime"/> reads only the
/// process's own user and kernel time, so a test process that shells out to a compiler or runtime appears idle
/// while its children saturate the machine. On Linux, <c>/proc/&lt;pid&gt;/stat</c> carries both the process's own
/// ticks and its waited-for children's (<c>cutime + cstime</c>), and <c>/proc/&lt;pid&gt;/task/*/children</c> lists
/// still-running direct children so live descendants are counted before they are reaped without double-counting once
/// they exit.
/// </summary>
internal static class ProcessTreeCpu
{
    private const int ScClkTckLinux = 2;
    private const int MaxReconcileAttempts = 3;

    private static readonly long TicksPerClockTick = ReadTicksPerClockTick();

    [DllImport("libc", EntryPoint = "sysconf")]
    private static extern long Sysconf(int name);

    private static long ReadTicksPerClockTick()
    {
        if (!OperatingSystem.IsLinux())
        {
            return TimeSpan.TicksPerSecond / 100;
        }

        try
        {
            var hz = Sysconf(ScClkTckLinux);
            if (hz > 0 && hz <= TimeSpan.TicksPerSecond)
            {
                return TimeSpan.TicksPerSecond / hz;
            }
        }
        catch
        {
            // Fallback to the standard Linux USER_HZ (100).
        }

        return TimeSpan.TicksPerSecond / 100;
    }

    /// <summary>CPU used by <paramref name="process"/> and its descendants, or null once it has exited.</summary>
    public static TimeSpan? TryRead(Process process, bool includeLiveChildren = true)
    {
        if (!OperatingSystem.IsLinux())
        {
            return process.HasExited ? null : process.TotalProcessorTime;
        }

        if (process.HasExited)
        {
            return null;
        }

        var pid = process.Id;
        var ticks = includeLiveChildren ? ReadTreeTicks(pid) : ReadStatTicks(pid);
        return ticks is { } total ? TimeSpan.FromTicks((long)total * TicksPerClockTick) : null;
    }

    private static ulong? ReadTreeTicks(int rootPid)
    {
        var visited = new HashSet<int>();
        var pending = new Queue<int>();

        for (var attempt = 0; attempt < MaxReconcileAttempts; attempt++)
        {
            if (ReadStatParts(rootPid) is not { } rootBefore)
            {
                return null;
            }

            visited.Clear();
            pending.Clear();
            visited.Add(rootPid);
            ulong total = rootBefore.Own + rootBefore.WaitedChildren;
            EnqueueChildren(rootPid, visited, pending);

            while (pending.Count > 0)
            {
                var pid = pending.Dequeue();
                if (ReadStatParts(pid) is not { } child)
                {
                    continue;
                }

                total += child.Own + child.WaitedChildren;
                EnqueueChildren(pid, visited, pending);
            }

            // If the root process reaped a child during the walk, its cutime/cstime grew after we sampled
            // rootBefore and that child's ticks may have dropped out of the live walk. Re-read so the sample
            // stays consistent.
            if (ReadStatParts(rootPid) is not { } rootAfter)
            {
                return null;
            }

            if (rootAfter.WaitedChildren == rootBefore.WaitedChildren || attempt == MaxReconcileAttempts - 1)
            {
                return total;
            }
        }

        return null;
    }

    private static void EnqueueChildren(int pid, HashSet<int> visited, Queue<int> pending)
    {
        var taskDir = $"/proc/{pid}/task";
        try
        {
            foreach (var tidDir in Directory.EnumerateDirectories(taskDir))
            {
                var childrenPath = Path.Combine(tidDir, "children");
                byte[] bytes;
                try
                {
                    bytes = File.ReadAllBytes(childrenPath);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                ReadOnlySpan<byte> span = bytes;
                while (span.Length > 0)
                {
                    while (span.Length > 0 && span[0] <= (byte)' ')
                    {
                        span = span[1..];
                    }

                    if (span.Length == 0)
                    {
                        break;
                    }

                    if (!Utf8Parser.TryParse(span, out int childPid, out var consumed) || consumed == 0)
                    {
                        break;
                    }

                    span = span[consumed..];
                    if (childPid > 0 && visited.Add(childPid))
                    {
                        pending.Enqueue(childPid);
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Process or task exited while walking its children.
        }
    }

    /// <summary>Reads <c>utime + stime + cutime + cstime</c> (fields 14–17) from <c>/proc/&lt;pid&gt;/stat</c>.</summary>
    internal static ulong? ReadStatTicks(int pid) =>
        ReadStatParts(pid) is { } parts ? parts.Own + parts.WaitedChildren : null;

    private static (ulong Own, ulong WaitedChildren)? ReadStatParts(int pid)
    {
        Span<byte> stackBuf = stackalloc byte[1024];
        if (!TryReadSmallFile($"/proc/{pid}/stat", stackBuf, out var len) || len == 0)
        {
            return null;
        }

        if (len < stackBuf.Length)
        {
            return ParseStatParts(stackBuf[..len]);
        }

        try
        {
            return ParseStatParts(File.ReadAllBytes($"/proc/{pid}/stat"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static (ulong Own, ulong WaitedChildren)? ParseStatParts(ReadOnlySpan<byte> data)
    {
        var close = data.LastIndexOf((byte)')');
        if (close < 0 || close + 2 >= data.Length)
        {
            return null;
        }

        var span = data[(close + 2)..];
        // After ") ", field 3 (state) is index 0; fields 14-17 (utime, stime, cutime, cstime) are indices 11-14.
        for (var skip = 0; skip < 11; skip++)
        {
            var sp = span.IndexOf((byte)' ');
            if (sp < 0)
            {
                return null;
            }

            span = span[(sp + 1)..];
        }

        Span<ulong> vals = stackalloc ulong[4];
        for (var i = 0; i < 4; i++)
        {
            if (!Utf8Parser.TryParse(span, out ulong val, out var consumed) || consumed == 0)
            {
                return null;
            }

            vals[i] = val;
            span = span[consumed..];
            if (span.Length > 0 && span[0] == (byte)' ')
            {
                span = span[1..];
            }
        }

        return (vals[0] + vals[1], vals[2] + vals[3]);
    }

    private static bool TryReadSmallFile(string path, Span<byte> buffer, out int bytesRead)
    {
        bytesRead = 0;
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            bytesRead = RandomAccess.Read(handle, buffer, 0);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
