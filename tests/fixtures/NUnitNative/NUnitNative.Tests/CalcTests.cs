using NUnit.Framework;
using NUnitNative;

namespace NUnitNative.Tests;

public class CalcTests
{
    [Test]
    public void Adds() => Assert.That(Calc.Add(1, 2), Is.EqualTo(3));

    [TestCase(2, 3, 5)]
    [TestCase(10, -4, 6)]
    public void Adds_rows(int a, int b, int expected) => Assert.That(Calc.Add(a, b), Is.EqualTo(expected));

    [Test]
    public void Threshold_pins_the_cctor() => Assert.That(Calc.Threshold, Is.EqualTo(15));

    // Covers Twice without killing its mutant: 0 + 0 == 0 - 0. Twice, with identical rows, so two cases
    // share one full name.
    private static IEnumerable<int> Zeros() => [0, 0];

    [TestCaseSource(nameof(Zeros))]
    public void Twice_zero(int n) => Assert.That(Calc.Twice(n), Is.EqualTo(0));

    [Test]
    public void Triples([Random(1, 1000, 3)] int n) => Assert.That(Calc.Triple(n), Is.EqualTo(n * 3));

    // NUnit runs an explicit test only when a filter names it. If the host ever ran it, the baseline would be red.
    [Test, Explicit("never part of a normal run")]
    public void Explicit_always_fails() => Assert.Fail("an explicit test ran");
}

// Thirty more tests covering Add, run after CalcTests. A warm kill of Add fails first in CalcTests, so a run
// that bails on that failure never starts most of these.
public class TailTests
{
    private static IEnumerable<int> Rows() => Enumerable.Range(1, 30);

    [TestCaseSource(nameof(Rows))]
    public void Adds_one(int k) => Assert.That(Calc.Add(k, 1), Is.EqualTo(k + 1));
}

[Explicit]
public class ManualTests
{
    [Test]
    public void Under_an_explicit_fixture_always_fails() => Assert.Fail("a test under an explicit fixture ran");
}
