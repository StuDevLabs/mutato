using Lib;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Lib.Tests;

// The first suite: its gaps are Scale's (a zero operand) and Half's (zero). It never calls IsPositive.
public class UnitTests
{
    [Test]
    public async Task Scale_by_a_zero_operand() => await Assert.That(Calc.Scale(0, 7)).IsEqualTo(0);

    [Test]
    public async Task Half_of_zero() => await Assert.That(Calc.Half(0)).IsEqualTo(0);
}
