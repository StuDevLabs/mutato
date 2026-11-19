using System.Diagnostics;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>The runtime settings a test host is started with.</summary>
public class TestHostEnvTests
{
    [Test]
    public async Task A_test_host_starts_with_tiered_PGO_off()
    {
        var psi = new ProcessStartInfo("dotnet");
        psi.Environment.Remove(TestHostEnv.TieredPgoVariable);
        psi.Environment.Remove("COMPlus_TieredPGO");
        TestHostEnv.Scrub(psi);
        await Assert.That(psi.Environment[TestHostEnv.TieredPgoVariable]).IsEqualTo("0");
    }

    [Test]
    [Arguments("DOTNET_TieredPGO")]
    [Arguments("COMPlus_TieredPGO")]
    public async Task A_tiered_PGO_setting_the_user_made_is_kept(string name)
    {
        var psi = new ProcessStartInfo("dotnet");
        psi.Environment.Remove(TestHostEnv.TieredPgoVariable);
        psi.Environment.Remove("COMPlus_TieredPGO");
        psi.Environment[name] = "1";
        TestHostEnv.Scrub(psi);
        await Assert.That(psi.Environment[name]).IsEqualTo("1");
        if (name != TestHostEnv.TieredPgoVariable)
        {
            await Assert.That(psi.Environment.ContainsKey(TestHostEnv.TieredPgoVariable)).IsFalse();
        }
    }
}
