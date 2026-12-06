using System.Diagnostics;
using NUnit.Framework;
using NUnit313VsTest;

namespace NUnit313VsTest.Tests;

public class CalcTests
{
    [Test]
    public void Adds() => Assert.That(Calc.Add(1, 2), Is.EqualTo(3));

    [TestCase(2, 3, 5)]
    [TestCase(10, -4, 6)]
    public void Adds_rows(int a, int b, int expected) => Assert.That(Calc.Add(a, b), Is.EqualTo(expected));

    // #819: NUnit captures Console.Error while a test runs, and adapter 4.5 hands each line back to the host as a
    // Warning message. A host that echoed the message to Console.Error fed NUnit the same line again: this one line
    // took 22 s and 3.8 GB, and a suite with more output died of a stack overflow. Run straight, it takes well under
    // a millisecond.
    [Test]
    public void Adds_and_writes_to_stderr()
    {
        var clock = Stopwatch.StartNew();
        Console.Error.WriteLine("a line on stderr from inside a test");
        Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)), "the host echoed the line back into NUnit");
        Assert.That(Calc.Add(4, 5), Is.EqualTo(9));
    }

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
