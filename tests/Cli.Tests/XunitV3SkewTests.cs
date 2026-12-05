using System.Reflection;
using System.Reflection.Emit;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>#363 and #482: the in-process xUnit v3 host has a driver per major (3.x and 4.x), and a suite on any other
/// major goes to MTP.</summary>
public class XunitV3SkewTests
{
    private const int Unserved = 5;

    [Test]
    public async Task Each_served_major_has_its_driver_other_majors_none_and_unreadable_is_not_evidence()
    {
        await Assert.That(TestHostRegistry.XunitDriverFor(new Version(3, 0, 0))).IsEqualTo("Mutato.Xunit3Driver");
        await Assert.That(TestHostRegistry.XunitDriverFor(new Version(3, 9, 9))).IsEqualTo("Mutato.Xunit3Driver");
        await Assert.That(TestHostRegistry.XunitDriverFor(new Version(4, 0, 2))).IsEqualTo("Mutato.XunitDriver");
        await Assert.That(TestHostRegistry.XunitDriverFor(new Version(Unserved, 0, 0))).IsNull();
        await Assert.That(TestHostRegistry.XunitDriverFor(new Version(2, 0, 0))).IsNull();
        // An empty marker file (what the registry tests fake) reads as null: keep the in-process route.
        await Assert.That(TestHostRegistry.XunitDriverFor(null)).IsEqualTo("Mutato.Xunit3Driver");
    }

    [Test]
    public async Task A_4x_suite_selects_the_in_process_host_over_its_mtp_adapter()
    {
        var dir = Suite(new Version(4, 0, 2), "xunit.v3.runner.common.dll", "xunit.v3.mtp-v2.dll");
        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("xunit");
    }

    [Test]
    public async Task A_3x_suite_selects_the_in_process_host_over_its_mtp_adapter()
    {
        var dir = Suite(new Version(3, 2, 2), "xunit.v3.runner.common.dll", "xunit.v3.mtp-v2.dll");
        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("xunit");
    }

    [Test]
    public async Task A_major_with_no_host_falls_back_to_mtp()
    {
        var dir = Suite(new Version(Unserved, 0, 0), "xunit.v3.runner.common.dll", "xunit.v3.mtp-v2.dll");
        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("mtp");
    }

    [Test]
    [Arguments(3)]
    [Arguments(4)]
    public async Task A_suite_without_the_runner_the_driver_binds_falls_back_to_mtp(int major)
    {
        var dir = Suite(new Version(major, 0, 2), "xunit.v3.mtp-v2.dll");
        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("mtp");
    }

    [Test]
    public async Task Explicit_host_xunit_is_refused_across_a_skew_and_accepted_on_the_driver()
    {
        var unserved = Suite(new Version(Unserved, 0, 0), "xunit.v3.runner.common.dll", "xunit.v3.mtp-v2.dll");
        await Assert.That(HostGate.Evaluate(unserved, "xunit")).IsNull();
        var served = Suite(new Version(4, 0, 2), "xunit.v3.runner.common.dll", "xunit.v3.mtp-v2.dll");
        await Assert.That(HostGate.Evaluate(served, "xunit")).IsEqualTo("xunit");
    }

    /// <summary>A test dir whose xunit.v3.core.dll is a real assembly at this version, since that is
    /// what the routing reads, with empty marker files beside it.</summary>
    private static string Suite(Version core, params string[] markers)
    {
        var dir = Directory.CreateTempSubdirectory("xunit-skew-").FullName;
        var assembly = new PersistedAssemblyBuilder(
            new AssemblyName("xunit.v3.core") { Version = core },
            typeof(object).Assembly);
        assembly.DefineDynamicModule("xunit.v3.core");
        assembly.Save(Path.Combine(dir, "xunit.v3.core.dll"));
        foreach (var marker in markers)
        {
            File.WriteAllBytes(Path.Combine(dir, marker), []);
        }
        return dir;
    }
}
