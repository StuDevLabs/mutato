using System.Diagnostics;

namespace Mutato.Cli;

/// <summary>
/// How many warm lanes a run gets by default. Hyper-threads add almost nothing to a CPU-bound test
/// run and they make every test slower: on Cake.Core (8 cores, 16 threads) 8 lanes finish in 86 s and
/// 15 in 82 s, at 27% more CPU and twice the hard-kills. So the default follows physical cores, on
/// the OSes that can say how many there are.
/// </summary>
internal static class CpuTopology
{
    /// <summary>Physical cores when known, but never above <c>logical - 1</c>, the default this
    /// replaced: <paramref name="logical"/> already honours a cgroup limit and CPU affinity, which a
    /// count of the machine's cores knows nothing about, and one thread stays free for the
    /// orchestrator.</summary>
    public static int DefaultWorkers(int logical, int? physical)
    {
        var spare = Math.Max(1, logical - 1);
        return physical is > 0 ? Math.Min(spare, physical.Value) : spare;
    }

    public static int DefaultWorkers() => DefaultWorkers(Environment.ProcessorCount, PhysicalCores());

    /// <summary>The machine's physical core count, or null where it cannot be read. Windows returns
    /// null for now, and so keeps the logical-minus-one default.</summary>
    internal static int? PhysicalCores()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return LinuxPhysicalCores("/sys/devices/system/cpu");
            }

            if (OperatingSystem.IsMacOS())
            {
                return MacPhysicalCores();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            // A sandbox or a stripped-down container can hide these. The old default still works.
        }

        return null;
    }

    /// <summary>Distinct (package, core) pairs across the CPUs sysfs lists. Core ids repeat across
    /// sockets, so the core id alone undercounts a multi-socket machine. Null when sysfs has no
    /// topology, as under some virtualisation.</summary>
    internal static int? LinuxPhysicalCores(string cpuRoot)
    {
        if (!Directory.Exists(cpuRoot))
        {
            return null;
        }

        var cores = new HashSet<(string Package, string Core)>();
        foreach (var cpu in Directory.EnumerateDirectories(cpuRoot, "cpu*"))
        {
            var name = Path.GetFileName(cpu);
            // cpuidle, cpufreq and friends match the glob too.
            if (!name[3..].All(char.IsAsciiDigit) || name.Length == 3)
            {
                continue;
            }

            var core = Path.Combine(cpu, "topology", "core_id");
            var package = Path.Combine(cpu, "topology", "physical_package_id");
            // An offline CPU has no topology directory.
            if (File.Exists(core) && File.Exists(package))
            {
                cores.Add((File.ReadAllText(package).Trim(), File.ReadAllText(core).Trim()));
            }
        }

        return cores.Count > 0 ? cores.Count : null;
    }

    private static int? MacPhysicalCores()
    {
        using var p = Process.Start(new ProcessStartInfo("sysctl", "-n hw.physicalcpu")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        });
        if (p is null)
        {
            return null;
        }

        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return int.TryParse(text.Trim(), out var n) && n > 0 ? n : null;
    }
}
