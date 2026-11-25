using System.Globalization;

namespace Mutato.Cli;

/// <summary>
/// The memory the run's processes share: the tightest cgroup limit over this process (#609), or the machine's memory
/// where none is set. Every test process the run starts lands in the same cgroup, so the limit is theirs together, and
/// crossing it OOM-kills the run: <c>job</c>, CI containers and systemd units all set one.
/// <para>
/// Read here rather than taken from <c>GC.GetGCMemoryInfo().TotalAvailableMemoryBytes</c>, which only stands in for it.
/// Under a cgroup limit the runtime reports its default heap hard limit, 75% of the cgroup's, so a budget taken from it
/// was 0.6 of the cap, not the 0.8 <see cref="ColdAdmission.MemoryShare"/> says. Nor does it read <c>memory.high</c>,
/// past which the kernel throttles the cgroup's processes and every test runs slow.
/// </para>
/// </summary>
internal static class MemoryLimit
{
    /// <summary>Above this a cgroup v1 limit means none: the kernel writes the page-rounded largest long.</summary>
    private const long V1Unlimited = 1L << 60;

    private static readonly Lazy<long> Machine = new(() => Read(
        TryRead("/proc/self/cgroup"),
        TryRead("/proc/self/mountinfo"),
        TryRead,
        PhysicalBytes(TryRead("/proc/meminfo")),
        GC.GetGCMemoryInfo().TotalAvailableMemoryBytes));

    /// <summary>The run's memory limit, read once.</summary>
    public static long Bytes => Machine.Value;

    /// <summary>The limit: the smallest <c>memory.max</c> or <c>memory.high</c> (cgroup v2) or
    /// <c>memory.limit_in_bytes</c> (v1) from this process's cgroup up to the root, capped at
    /// <paramref name="physical"/>; <paramref name="fallback"/> where no cgroup sets one.</summary>
    /// <param name="procSelfCgroup">The text of <c>/proc/self/cgroup</c>, null off Linux.</param>
    /// <param name="mountinfo">The text of <c>/proc/self/mountinfo</c>, which says where each hierarchy is mounted
    /// and which of its cgroups the mount shows as its root; null to take the usual mounts at their roots.</param>
    /// <param name="read">Reads a file, null when it can't.</param>
    /// <param name="physical">The machine's memory (MemTotal), 0 when unknown.</param>
    /// <param name="fallback">What the runtime reports available, for where there is no cgroup to read.</param>
    internal static long Read(string? procSelfCgroup, string? mountinfo, Func<string, string?> read, long physical,
        long fallback)
    {
        long? tightest = null;
        foreach (var dir in CgroupDirs(procSelfCgroup, Mounts(mountinfo)))
        {
            foreach (var file in new[] { "memory.max", "memory.high", "memory.limit_in_bytes" })
            {
                if (read($"{dir}/{file}")?.Trim() is { } text
                    && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes)
                    && bytes > 0 && bytes < V1Unlimited)
                {
                    tightest = Math.Min(tightest ?? long.MaxValue, bytes);
                }
            }
        }

        return tightest is { } limit ? physical > 0 ? Math.Min(limit, physical) : limit : fallback;
    }

    /// <summary>Where the v2 hierarchy and the v1 memory controller are mounted, and the cgroup each mount shows as
    /// its root, from <c>/proc/self/mountinfo</c>: <c>id parent dev root mountpoint options … - fstype source
    /// superoptions</c>.</summary>
    private static (Mount? V2, Mount? V1) Mounts(string? mountinfo)
    {
        Mount? v2 = null, v1 = null;
        foreach (var line in (mountinfo ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Trim().Split(' ');
            var dash = Array.IndexOf(fields, "-");
            if (dash < 5 || dash + 3 >= fields.Length)
            {
                continue;
            }

            var mount = new Mount(Unescape(fields[4]), Unescape(fields[3]));
            if (fields[dash + 1] == "cgroup2")
            {
                v2 ??= mount;
            }
            else if (fields[dash + 1] == "cgroup" && fields[dash + 3].Split(',').Contains("memory"))
            {
                v1 ??= mount;
            }
        }

        return (v2, v1);
    }

    /// <summary>The cgroup directories holding this process's memory limits, the process's own first: the v2 unified
    /// one (<c>0::/path</c>) and the v1 memory controller's, each with every ancestor up to the mount. A mount whose
    /// root is a cgroup below the top (a container without its own cgroup namespace sees <c>/docker/abc</c> mounted
    /// at <c>/sys/fs/cgroup</c>) shows that cgroup's descendants under the mount point, so its root comes off the
    /// path first; a container mounts its own cgroup at the root, so walking up also finds the limit where the path
    /// doesn't resolve.</summary>
    private static IEnumerable<string> CgroupDirs(string? procSelfCgroup, (Mount? V2, Mount? V1) mounts)
    {
        foreach (var line in (procSelfCgroup ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split(':', 3);
            if (parts.Length != 3)
            {
                continue;
            }

            var mount = parts[0] == "0" && parts[1] == ""
                ? mounts.V2 ?? new Mount("/sys/fs/cgroup", "/")
                : parts[1].Split(',').Contains("memory")
                    ? mounts.V1 ?? new Mount("/sys/fs/cgroup/memory", "/")
                    : null;
            if (mount is null)
            {
                continue;
            }

            var path = Below(parts[2].TrimEnd('/'), mount.Root.TrimEnd('/'));
            while (true)
            {
                yield return mount.Point.TrimEnd('/') + path;
                if (path.Length == 0)
                {
                    break;
                }

                path = path[..path.LastIndexOf('/')];
            }
        }
    }

    /// <summary><paramref name="path"/> relative to the mount's <paramref name="root"/>, or as it is when it isn't
    /// below it.</summary>
    private static string Below(string path, string root) =>
        root.Length == 0 ? path
            : path == root ? ""
                : path.StartsWith(root + "/", StringComparison.Ordinal) ? path[root.Length..]
                    : path;

    /// <summary>mountinfo writes a space, tab, newline or backslash in a path as a three-digit octal escape.</summary>
    private static string Unescape(string s) => System.Text.RegularExpressions.Regex.Replace(
        s, @"\\([0-7]{3})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 8)).ToString());

    private sealed record Mount(string Point, string Root);

    /// <summary>MemTotal from <c>/proc/meminfo</c>, in bytes; 0 when it can't be read.</summary>
    internal static long PhysicalBytes(string? meminfo)
    {
        foreach (var line in (meminfo ?? "").Split('\n'))
        {
            if (line.StartsWith("MemTotal:", StringComparison.Ordinal)
                && long.TryParse(line["MemTotal:".Length..].Trim().Split(' ')[0], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var kb))
            {
                return kb * 1024;
            }
        }

        return 0;
    }

    private static string? TryRead(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
