using Mutato.Cli;

namespace Cli.Tests;

/// <summary>The second unmutated pass is on by default (#170), and stands down on its own only when
/// nobody asked for it and the suite is slow enough that running it again is a real cost.</summary>
public class RecheckPolicyTests
{
    [Test]
    [Arguments(false, false, null, "Auto")] // nothing said → the default
    [Arguments(true, false, false, "On")] // --recheck beats "recheck": false
    [Arguments(false, true, true, "Off")] // --no-recheck beats "recheck": true
    [Arguments(false, false, true, "On")] // config asks explicitly → no slow-suite stand-down
    [Arguments(false, false, false, "Off")]
    public async Task Flags_beat_config_beat_the_default(bool recheck, bool noRecheck, bool? config, string expected)
    {
        await Assert.That(RecheckPolicy.Mode(recheck, noRecheck, config)).IsEqualTo(Enum.Parse<RecheckMode>(expected));
    }

    [Test]
    [Arguments("Auto", 5, true)]
    [Arguments("Auto", 60, true)]
    [Arguments("Auto", 61, false)] // the default stands down on a slow coverage pass…
    [Arguments("On", 3600, true)] // …an explicit request never does
    [Arguments("Off", 1, false)]
    public async Task The_default_stands_down_only_on_a_slow_suite(string mode, int coverageSeconds, bool expected)
    {
        await Assert.That(
            RecheckPolicy.Runs(Enum.Parse<RecheckMode>(mode), TimeSpan.FromSeconds(coverageSeconds))).IsEqualTo(
            expected);
    }
}
