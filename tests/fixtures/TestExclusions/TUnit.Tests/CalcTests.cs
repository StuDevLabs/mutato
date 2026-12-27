namespace TestExclusions.TUnitSuite;

// Every test named Left_out fails, so the baseline is green only when each is left out by its own name, its category
// or its property; the coverage pass, every rerun and every cold run have to agree.
public class CalcTests
{
    [Test]
    public async Task Adds() => await Assert.That(Calc.Add(1, 2)).IsEqualTo(3);

    [Test]
    public async Task Seed_is_pinned() => await Assert.That(Calc.Seed).IsEqualTo(15);

    [Test]
    public async Task Twice_zero() => await Assert.That(Calc.Twice(0)).IsEqualTo(0);

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Left_out_by_name(int n) => await Assert.That(n).IsEqualTo(-1);

    [Test]
    [Category("Slow")]
    public async Task Left_out_by_category() => await Assert.That(Untouched.Seed + Calc.Twice(3)).IsEqualTo(-1);

    [Test]
    [Property("Kind", "Net")]
    public async Task Left_out_by_property() => await Assert.That(Untouched.Seed + Calc.Twice(3)).IsEqualTo(-1);
}

[Category("Live")]
public class LiveTests
{
    [Test]
    public async Task Left_out_with_its_class() => await Assert.That(Untouched.Seed + Calc.Twice(3)).IsEqualTo(-1);
}

public abstract class SharedTests
{
    [Test]
    public async Task Left_out_where_inherited() => await Assert.That(Untouched.Seed + Calc.Twice(3)).IsEqualTo(-1);
}

[InheritsTests]
public class DerivedTests : SharedTests;
