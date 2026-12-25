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
    private const int MaxDepth = 8;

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
        return ReadSubtreeTicks(rootPid, visited, 0);
    }

    private static ulong? ReadSubtreeTicks(int pid, HashSet<int> visited, int depth)
    {
        if (!visited.Add(pid) || depth > MaxDepth)
        {
            return 0;
        }

        if (ReadStatTicks(pid) is not { } own)
        {
            return depth == 0 ? null : 0;
        }

        var total = own;
        var taskDir = $"/proc/{pid}/task";
        try
        {
            Span<byte> buf = stackalloc byte[1024];
            foreach (var tidDir in Directory.EnumerateDirectories(taskDir))
            {
                var childrenPath = Path.Combine(tidDir, "children");
                if (!TryReadSmallFile(childrenPath, buf, out var len) || len == 0)
                {
                    continue;
                }

                var span = buf[..len];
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
                    if (childPid > 0 && ReadSubtreeTicks(childPid, visited, depth + 1) is { } childTicks)
                    {
                        total += childTicks;
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Process or task exited while walking its children.
        }

        return total;
    }

    /// <summary>Reads <c>utime + stime + cutime + cstime</c> (fields 14–17) from <c>/proc/&lt;pid&gt;/stat</c>.</summary>
    internal static ulong? ReadStatTicks(int pid)
    {
        Span<byte> buf = stackalloc byte[1024];
        if (!TryReadSmallFile($"/proc/{pid}/stat", buf, out var len) || len == 0)
        {
            return null;
        }

        var data = buf[..len];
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

        ulong sum = 0;
        for (var i = 0; i < 4; i++)
        {
            if (!Utf8Parser.TryParse(span, out ulong val, out var consumed) || consumed == 0)
            {
                return null;
            }

            sum += val;
            span = span[consumed..];
            if (span.Length > 0 && span[0] == (byte)' ')
            {
                span = span[1..];
            }
        }

        return sum;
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
