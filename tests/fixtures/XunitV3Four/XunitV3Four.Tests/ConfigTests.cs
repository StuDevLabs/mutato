using XunitV3Four;

namespace XunitV3Four.Tests;

// The run is ALWAYS scoped: --test-class XunitV3Four.Tests.ConfigTests. Only this class
// may execute — in the warm host AND in every cold subprocess.
public class ConfigTests
{
    [Fact]
    public void Threshold_pins_the_cctor()
    {
        Assert.Equal(15, Config.Threshold);
    }

    [Fact]
    public void Clamp_pins_both_branches()
    {
        Assert.Equal(15, Config.Clamp(40));
        Assert.Equal(3, Config.Clamp(3));
    }
}

// Deliberately ALWAYS RED and excluded by the scope: if any runner invocation drops or
// mistranslates the class filter (cold `-class`, warm --test-class), this fires and the
// harness sees it (red baseline, or the Untouched survivor spuriously Killed).
public class OtherTests
{
    [Fact]
    public void Tripwire_must_never_run()
    {
        Assert.Fail("scope leak: --test-class XunitV3Four.Tests.ConfigTests did not exclude OtherTests");
    }
}
