using ColdBudget;

namespace ColdBudget.Tests;

// The whole point of this fixture: a suite whose SUMMED test time (12 × 1s) is an order of magnitude
// larger than its WALL time (~1s — they are 12 separate classes, so 12 separate collections, and
// xUnit runs collections in parallel). Sizing the cold phase's timeouts off the sum instead of the
// wall inflates them by however many tests run at once, which is the Polly cold-tail incident.
//
// The delay lives in a base class purely to keep this file short; each derived class is its own
// collection, which is what buys the parallelism. maxParallelThreads is pinned in xunit.runner.json
// so the wall does not depend on the core count of whatever machine runs the engine tests.
public abstract class SlowCase
{
    protected const int DelayMs = 1_000;

    [Fact]
    public async Task Waits() => await Task.Delay(DelayMs);
}

public class Slow01 : SlowCase { }
public class Slow02 : SlowCase { }
public class Slow03 : SlowCase { }
public class Slow04 : SlowCase { }
public class Slow05 : SlowCase { }
public class Slow06 : SlowCase { }
public class Slow07 : SlowCase { }
public class Slow08 : SlowCase { }
public class Slow09 : SlowCase { }
public class Slow10 : SlowCase { }
public class Slow11 : SlowCase { }
public class Slow12 : SlowCase { }

// Makes the COLD one-shot — and only it — long enough to be observed, so the run's own reporting of
// its cold tail can be asserted. Gated on MUTANT_ACTIVE_ID, which only the cold recipe sets (warm
// lanes activate mutants through the host protocol), exactly as the ColdHang fixture does: the
// baseline and the warm sweep pay nothing for it.
//
// MANY SHORT tests rather than one long sleep, and they share a class (one collection = sequential)
// so the delays add up instead of overlapping. Both properties are load-bearing:
//   * the tail has to last longer than the 5s heartbeat interval to produce a beat at all, and
//   * a result has to land more often than the stall window, or the cold run is correctly judged hung
//     and killed — one 12s sleep looks exactly like the parked-thread hang this guard exists for.
// And no more than 6 of them: the 10s cold deadline is armed as the tests start, so a longer tail
// would turn this survivor into a deadline kill on a loaded box.
public class ColdTailIsSlow
{
    private static async Task Beat()
    {
        if (Environment.GetEnvironmentVariable("MUTANT_ACTIVE_ID") is not null)
        {
            await Task.Delay(1_000);
        }
    }

    [Fact] public async Task Beat01() => await Beat();
    [Fact] public async Task Beat02() => await Beat();
    [Fact] public async Task Beat03() => await Beat();
    [Fact] public async Task Beat04() => await Beat();
    [Fact] public async Task Beat05() => await Beat();
    [Fact] public async Task Beat06() => await Beat();
}

// Fast, and the only tests that touch the mutated library: the warm mutant re-runs just these,
// so the sweep stays quick while the COLD run still has to replay every test in the assembly.
public class ConfigTests
{
    [Fact]
    public void Threshold_pins_the_cctor()
    {
        Assert.Equal(15, Config.Threshold);
    }

    [Fact]
    public void Double_pins_the_warm_mutant()
    {
        Assert.Equal(8, Limits.Double(4));
    }
}
