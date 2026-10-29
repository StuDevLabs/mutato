using NUnit.Framework;
using NUnitVsTest;

namespace NUnitVsTest.Tests;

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
}
