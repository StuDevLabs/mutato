using Mutato.Cli;

namespace Cli.Tests;

public class CpuTopologyTests
{
    [Test]
    [Arguments(16, 8, 8)] // SMT: physical cores, the case this default exists for
    [Arguments(12, 12, 11)] // no SMT: one thread stays free, as before
    [Arguments(4, 2, 2)] // a small SMT CI runner
    [Arguments(4, 64, 3)] // a cgroup limit on a large host: the limit wins over the machine's cores
    [Arguments(1, 1, 1)] // never zero lanes
    public async Task Default_follows_physical_cores_within_the_logical_limit(int logical, int physical, int expected)
    {
        await Assert.That(CpuTopology.DefaultWorkers(logical, physical)).IsEqualTo(expected);
    }

    [Test]
    public async Task Unknown_topology_keeps_logical_minus_one()
    {
        await Assert.That(CpuTopology.DefaultWorkers(16, null)).IsEqualTo(15);
    }

    [Test]
    public async Task Sysfs_counts_siblings_once_and_keeps_sockets_apart()
    {
        using var root = new CpuTree();
        root.Cpu("cpu0", package: 0, core: 0);
        root.Cpu("cpu1", package: 0, core: 0); // the hyper-thread sibling of cpu0
        root.Cpu("cpu2", package: 0, core: 1);
        root.Cpu("cpu3", package: 1, core: 0); // same core id, other socket: a different core
        Directory.CreateDirectory(Path.Combine(root.Path, "cpufreq")); // not a CPU
        Directory.CreateDirectory(Path.Combine(root.Path, "cpuidle")); // not a CPU
        Directory.CreateDirectory(Path.Combine(root.Path, "cpu4")); // offline: no topology

        await Assert.That(CpuTopology.LinuxPhysicalCores(root.Path)).IsEqualTo(3);
    }

    [Test]
    public async Task Sysfs_without_topology_reads_as_unknown()
    {
        using var root = new CpuTree();
        Directory.CreateDirectory(Path.Combine(root.Path, "cpu0"));

        await Assert.That(CpuTopology.LinuxPhysicalCores(root.Path)).IsNull();
        await Assert.That(CpuTopology.LinuxPhysicalCores(Path.Combine(root.Path, "missing"))).IsNull();
    }

    private sealed class CpuTree : IDisposable
    {
        public string Path
        {
            get;
        } = Directory.CreateTempSubdirectory("mutato-cpu-").FullName;

        public void Cpu(string name, int package, int core)
        {
            var topology = System.IO.Path.Combine(Path, name, "topology");
            Directory.CreateDirectory(topology);
            File.WriteAllText(System.IO.Path.Combine(topology, "physical_package_id"), $"{package}\n");
            File.WriteAllText(System.IO.Path.Combine(topology, "core_id"), $"{core}\n");
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
