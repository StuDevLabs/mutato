using TestConfigSerial;

// Enough threads for the two gate collections to overlap on any runner, a one-processor one included (xUnit's default
// is one thread per processor). In code, not config, so every host applies it and only testconfig.json's
// parallelizeTestCollections:false keeps the gates apart.
#if XUNIT4
[assembly: Xunit.v3.Parallelization(MaxThreads = 4)]
#else
[assembly: CollectionBehavior(MaxParallelThreads = 4)]
#endif

namespace TestConfigSerial.Tests;

// #679: the suite turns collection parallelism off only in testconfig.json, as Humanizer does. Its two gate
// collections race on a static, so a host that ignores testconfig.json runs them side by side and fails the gate:
// a red baseline warm, and a spurious kill for every cold mutant.
public static class Gate
{
    private static int _active;

    public static void Enter(string who)
    {
        var now = Interlocked.Increment(ref _active);
        try
        {
            if (now != 1)
            {
                throw new InvalidOperationException(
                    $"parallel overlap detected ({who}: {now} active): testconfig.json parallelizeTestCollections:false was not honored");
            }

            Thread.Sleep(250);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }
}

// Two classes, two test collections: only serial collection execution passes.
public class GateATests
{
    [Fact]
    public void A_holds_the_gate() => Gate.Enter("A");
}

public class GateBTests
{
    [Fact]
    public void B_holds_the_gate() => Gate.Enter("B");
}

public class ConfigTests
{
    [Fact]
    public void Threshold_is_pinned() => Assert.Equal(15, Config.Threshold);

    [Fact]
    public void Seed_is_read() => Assert.True(Config.Seed != int.MinValue);

    [Fact]
    public void Add_is_pinned() => Assert.Equal(5, Calc.Add(2, 3));
}
