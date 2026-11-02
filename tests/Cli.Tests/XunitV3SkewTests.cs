using System.Reflection;
using System.Reflection.Emit;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>#363 and #482 — an in-process xUnit v3 host binds only the majors it was built for: mutato's
/// own pin, and the isolated driver's.</summary>
public class XunitV3SkewTests
{
    private const int Unserved = TestHostRegistry.XunitDriverMajor + 1;

    [Test]
    public async Task Host_pin_is_readable_from_mutatos_own_deployment()
    {
        // The whole gate keys off this; if the copy ever stops being beside Mutato.Cli.dll the
        // gate degrades to "can bind" silently, and this is the test that says so.
        await Assert.That(TestHostRegistry.HostXunitV3Core).IsNotNull();
    }

    [Test]
    public async Task The_pin_and_the_driver_bind_other_majors_do_not_and_unreadable_is_not_evidence()
    {
        var host = TestHostRegistry.HostXunitV3Core!;
        await Assert.That(TestHostRegistry.XunitV3HostCanBind(new Version(host.Major, 0, 0))).IsTrue();
        await Assert.That(TestHostRegistry.XunitV3HostCanBind(new Version(host.Major, 9, 9))).IsTrue();
        await Assert.That(
            TestHostRegistry.XunitV3HostCanBind(new Version(TestHostRegistry.XunitDriverMajor, 0, 0))).IsTrue();
        await Assert.That(TestHostRegistry.XunitV3HostCanBind(new Version(Unserved, 0, 0))).IsFalse();
        await Assert.That(TestHostRegistry.XunitV3HostCanBind(new Version(host.Major - 1, 0, 0))).IsFalse();
        // An empty marker file (what the registry tests fake) reads as null: keep the old route.
        await Assert.That(TestHostRegistry.XunitV3HostCanBind(null)).IsTrue();
    }

    [Test]
    public async Task A_4x_suite_selects_the_in_process_host_over_its_mtp_adapter()
    {
        var dir = Suite(new Version(4, 0, 2), "xunit.v3.runner.common.dll", "xunit.v3.mtp-v2.dll");
        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("xunit");
    }

    [Test]
    public async Task A_3x_suite_stays_off_the_driver()
    {
        var pin = TestHostRegistry.HostXunitV3Core!;
        await Assert.That(TestHostRegistry.UsesXunitDriver(pin)).IsFalse();
        await Assert.That(TestHostRegistry.Resolve(Suite(pin, "xunit.v3.mtp-v2.dll"), null)).IsEqualTo("xunit");
    }

    [Test]
    public async Task A_major_with_no_host_falls_back_to_mtp()
    {
        var dir = Suite(new Version(Unserved, 0, 0), "xunit.v3.runner.common.dll", "xunit.v3.mtp-v2.dll");
        await Assert.That(TestHostRegistry.Resolve(dir, null)).IsEqualTo("mtp");
    }

    [Test]
    public async Task A_4x_suite_without_the_runner_the_driver_binds_falls_back_to_mtp()
    {
        var dir = Suite(new Version(4, 0, 2), "xunit.v3.mtp-v2.dll");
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
