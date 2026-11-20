using TUnit.Core;
using TUnitColdProbe;

namespace TUnitColdProbe.Tests;

public class RatesTests
{
    // Slower than Needs_warm_up, so the probe's fastest-first set run reaches Needs_warm_up's failure first.
    [Test]
    public async Task Scaled_uses_base()
    {
        await Task.Delay(30);
        await Assert.That(Rates.Scaled(2)).IsEqualTo(30);
    }

    [Test]
    public async Task Seed_is_read() => await Assert.That(Rates.Seed).IsNotEqualTo(int.MinValue);
}

// A pair that passes in the suite, where Order runs them in turn: Needs_warm_up depends on what Warm_up left behind,
// so it fails alone. Warm_up doesn't touch Rates, so it never runs in the probe's workers, and Needs_warm_up fails
// there under any mutant. It must never count as a killer: it fails alone with no mutant active.
public class OrderTests
{
    private static bool warmed;

    [Test, NotInParallel("order", Order = 1)]
    public async Task Warm_up()
    {
        await Task.Delay(50);
        warmed = true;
        await Assert.That(warmed).IsTrue();
    }

    [Test, NotInParallel("order", Order = 2)]
    public async Task Needs_warm_up()
    {
        await Assert.That(warmed).IsTrue();
        await Assert.That(Rates.Scaled(1)).IsPositive();
    }
}
