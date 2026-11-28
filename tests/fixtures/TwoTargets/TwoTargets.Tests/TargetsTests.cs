using Core;
using Extras;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace TwoTargets.Tests;

public class TargetsTests
{
    [Test]
    public async Task Add_pins_sum() => await Assert.That(Calc.Add(2, 3)).IsEqualTo(5);

    [Test]
    public async Task Scale_gap_zero_operand() => await Assert.That(Calc.Scale(0, 7)).IsEqualTo(0);

    [Test]
    [Arguments("abcd", true)]
    [Arguments("abc", false)]
    public async Task IsLong_pins_the_boundary(string s, bool expected) =>
        await Assert.That(Words.IsLong(s)).IsEqualTo(expected);

    [Test]
    public async Task Twice_doubles() => await Assert.That(Words.Twice(4)).IsEqualTo(8);
}
