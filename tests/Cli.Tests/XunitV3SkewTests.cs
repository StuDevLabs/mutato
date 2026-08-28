using Mutato.Cli;

namespace Cli.Tests;

/// <summary>#363 — the in-process xUnit v3 host binds only its own major.</summary>
public class XunitV3SkewTests
{
    [Test]
    public async Task Host_pin_is_readable_from_mutatos_own_deployment()
    {
        // The whole gate keys off this; if the copy ever stops being beside Mutato.Cli.dll the
        // gate degrades to "can bind" silently, and this is the test that says so.
        await Assert.That(TestHostRegistry.HostXunitV3Core).IsNotNull();
    }

    [Test]
    public async Task Same_major_binds_other_majors_do_not_and_unreadable_is_not_evidence()
    {
        var host = TestHostRegistry.HostXunitV3Core!;
        await Assert.That(TestHostRegistry.XunitV3HostCanBind(new Version(host.Major, 0, 0))).IsTrue();
        await Assert.That(TestHostRegistry.XunitV3HostCanBind(new Version(host.Major, 9, 9))).IsTrue();
        await Assert.That(TestHostRegistry.XunitV3HostCanBind(new Version(host.Major + 1, 0, 0))).IsFalse();
        await Assert.That(TestHostRegistry.XunitV3HostCanBind(new Version(host.Major - 1, 0, 0))).IsFalse();
        // An empty marker file (what the registry tests fake) reads as null: keep the old route.
        await Assert.That(TestHostRegistry.XunitV3HostCanBind(null)).IsTrue();
    }
}
