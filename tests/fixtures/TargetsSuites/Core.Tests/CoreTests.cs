using Core;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Core.Tests;

// The first suite, named for Core and reaching only it: Add is pinned, Scale's zero operand is a gap.
public class CoreTests
{
    [Test]
    public async Task Add_pins_the_sum() => await Assert.That(Calc.Add(2, 3)).IsEqualTo(5);

    [Test]
    public async Task Scale_by_a_zero_operand() => await Assert.That(Calc.Scale(0, 7)).IsEqualTo(0);
}
