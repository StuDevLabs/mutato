using Mutato.Cli.Sweep;

namespace Cli.Tests;

/// <summary>How two sweeps' run counts add up as one.</summary>
public class WarmRunStatsTests
{
    [Test]
    public async Task Timeout_hard_and_guard_kills_add_across_sweeps()
    {
        var a = new WarmRunStats { TimeoutKilled = 1, CrashKilled = 2, GuardKilled = 15, LanesMax = 4 };
        var b = new WarmRunStats { TimeoutKilled = 3, CrashKilled = 0, GuardKilled = 7, LanesMax = 1 };

        var sum = a.Plus(b);

        await Assert.That(sum.TimeoutKilled).IsEqualTo(4);
        await Assert.That(sum.CrashKilled).IsEqualTo(2);
        await Assert.That(sum.GuardKilled).IsEqualTo(22);
        await Assert.That(sum.LanesMax).IsEqualTo(4);
    }
}
