using Lib;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Lib.Integration.Tests;

// The second suite: it pins Scale, shares Half's gap, and alone reaches IsPositive, away from its boundary.
public class IntegrationTests
{
    [Test]
    public async Task Scale_pins_the_product() => await Assert.That(Calc.Scale(2, 3)).IsEqualTo(6);

    [Test]
    public async Task Half_of_zero_again() => await Assert.That(Calc.Half(0)).IsEqualTo(0);

    [Test]
    public async Task Five_is_positive() => await Assert.That(Calc.IsPositive(5)).IsTrue();
}
