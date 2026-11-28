using NUnit.Framework;
using NUnit3VsTest;

namespace NUnit3VsTest.Tests;

public class CalcTests
{
    [Test]
    public void Adds() => Assert.That(Calc.Add(1, 2), Is.EqualTo(3));

    [TestCase(2, 3, 5)]
    [TestCase(10, -4, 6)]
    public void Adds_rows(int a, int b, int expected) => Assert.That(Calc.Add(a, b), Is.EqualTo(expected));

    [Test]
    public void Triples() => Assert.That(Calc.Triple(4), Is.EqualTo(12));

    [Test]
    public void Threshold_pins_the_cctor() => Assert.That(Calc.Threshold, Is.EqualTo(15));

    // Covers Twice without killing its mutant: 0 + 0 == 0 - 0.
    [Test]
    public void Twice_zero() => Assert.That(Calc.Twice(0), Is.EqualTo(0));

    // Cover Offset without killing its mutant (#606): 3 + 7 and 3 - 7 are both non-zero.
    [Test]
    public void Offset_is_not_zero() => Assert.That(Calc.Offset(3), Is.Not.Zero);

    [Test]
    public void Offset_then_ignored()
    {
        _ = Calc.Offset(3);
        Assert.Ignore("exercises Offset, then ignores itself at run time");
    }

    [Test]
    public void Offset_then_inconclusive()
    {
        _ = Calc.Offset(3);
        Assert.Inconclusive("exercises Offset, then ends inconclusive");
    }
}
