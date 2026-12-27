using NUnit.Framework;

namespace TestExclusions.NUnitSuite;

// Every test named Left_out fails, so the baseline is green only when each is left out by its own name, its category
// or its property; the coverage pass, every rerun and every cold run have to agree.
public class CalcTests
{
    [Test]
    public void Adds() => Assert.That(Calc.Add(1, 2), Is.EqualTo(3));

    [Test]
    public void Seed_is_pinned() => Assert.That(Calc.Seed, Is.EqualTo(15));

    [Test]
    public void Twice_zero() => Assert.That(Calc.Twice(0), Is.EqualTo(0));

    [TestCase(1)]
    [TestCase(2)]
    public void Left_out_by_name(int n) => Assert.That(n, Is.EqualTo(-1));

    [Test]
    [Category("Slow")]
    public void Left_out_by_category() => Assert.That(Untouched.Seed + Calc.Twice(3), Is.EqualTo(-1));

    [Test]
    [Property("Kind", "Net")]
    public void Left_out_by_property() => Assert.That(Untouched.Seed + Calc.Twice(3), Is.EqualTo(-1));
}

[Category("Live")]
public class LiveTests
{
    [Test]
    public void Left_out_with_its_class() => Assert.That(Untouched.Seed + Calc.Twice(3), Is.EqualTo(-1));
}

public abstract class SharedTests
{
    [Test]
    public void Left_out_where_inherited() => Assert.That(Untouched.Seed + Calc.Twice(3), Is.EqualTo(-1));
}

public class DerivedTests : SharedTests;
