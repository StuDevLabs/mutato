using NUnit.Framework;
using NUnitOldAdapter;

namespace NUnitOldAdapter.Tests;

// One test per method, and one that calls nothing first, so the test before each caller is never that method's.
public class CalcTests
{
    [Test]
    public void A_calls_nothing() => Assert.That(1 + 1, Is.EqualTo(2));

    [Test]
    public void B_adds() => Assert.That(Calc.Add(2, 3), Is.EqualTo(5));

    [Test]
    public void C_triples() => Assert.That(Calc.Triple(4), Is.EqualTo(12));

    [Test]
    public void D_squares() => Assert.That(Calc.Square(5), Is.EqualTo(25));
}
