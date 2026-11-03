using TUnit.Core;
using TUnitDirectRedBaseline;

namespace TUnitDirectRedBaseline.Tests;

public class SumsTests
{
    // TestContext.Current is the engine's, and the direct host doesn't run the engine: red there,
    // green on MTP.
    [Test]
    public async Task Add_pins_sum_under_the_engine()
    {
        await Assert.That(TestContext.Current).IsNotNull();
        await Assert.That(Sums.Add(2, 3)).IsEqualTo(5);
        await Assert.That(Sums.Margin(1)).IsNotEqualTo(int.MinValue);
    }
}
