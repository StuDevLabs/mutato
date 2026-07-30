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
public class ColdTailIsSlow
{
    [Fact]
    public async Task Runs_long_enough_to_produce_a_heartbeat()
    {
        if (Environment.GetEnvironmentVariable("MUTANT_ACTIVE_ID") is not null)
        {
            await Task.Delay(12_000);
        }
    }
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
