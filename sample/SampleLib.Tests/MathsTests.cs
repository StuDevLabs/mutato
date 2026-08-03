using SampleLib;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace SampleLib.Tests;

public class MathsTests
{
    [Test]
    public async Task Compute_adds_then_doubles()
    {
        await Assert.That(Maths.Compute(10, 3)).IsEqualTo(26);
        await Assert.That(Maths.Compute(0, 0)).IsEqualTo(0);
    }

    [Test]
    [Arguments(1, true)]
    [Arguments(100, true)]
    [Arguments(0, false)]   // boundary: 0 is not positive
    [Arguments(-5, false)]
    public async Task IsPositive_checks_sign(int x, bool expected)
    {
        await Assert.That(Maths.IsPositive(x)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(5, 1, 10, true)]
    [Arguments(1, 1, 10, true)]    // lower boundary
    [Arguments(10, 1, 10, true)]   // upper boundary
    [Arguments(0, 1, 10, false)]
    [Arguments(11, 1, 10, false)]
    public async Task InRange_is_inclusive(int x, int lo, int hi, bool expected)
    {
        await Assert.That(Maths.InRange(x, lo, hi)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(50, "pass")]   // boundary
    [Arguments(49, "fail")]
    [Arguments(100, "pass")]
    public async Task Classify_uses_threshold(int score, string expected)
    {
        await Assert.That(Maths.Classify(score)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(15, 0)]
    [Arguments(30, 0)]
    [Arguments(3, 1)]
    [Arguments(9, 1)]
    [Arguments(5, 2)]
    [Arguments(10, 2)]
    [Arguments(7, 7)]
    public async Task Fizz_classifies(int n, int expected)
    {
        await Assert.That(Maths.Fizz(n)).IsEqualTo(expected);
    }

    [Test]
    public async Task SumTo_sums_first_n()
    {
        await Assert.That(Maths.SumTo(5)).IsEqualTo(15);  // 1+2+3+4+5
        await Assert.That(Maths.SumTo(1)).IsEqualTo(1);
        await Assert.That(Maths.SumTo(0)).IsEqualTo(0);
    }

    // Maths.Discount is deliberately covered by a *weak* test: it exercises both
    // branches and gives 100% line coverage, but never asserts the discount itself.
    // Its mutants should SURVIVE, demonstrating the tool detects a real test gap
    // that a coverage report calls green.
    [Test]
    public async Task Discount_returns_a_price()
    {
        await Assert.That(Maths.Discount(100m, 20)).IsGreaterThan(0m);
        await Assert.That(Maths.Discount(100m, 5)).IsGreaterThan(0m);
    }
}
