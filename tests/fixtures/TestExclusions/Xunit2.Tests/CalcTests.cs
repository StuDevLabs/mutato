using Xunit;

namespace TestExclusions.Xunit2Suite;

// Every test named Left_out fails, so the baseline is green only when each is left out by its own name, its category
// or its property; the coverage pass, every rerun and every cold run have to agree.
public class CalcTests
{
    [Fact]
    public void Adds() => Assert.Equal(3, Calc.Add(1, 2));

    [Fact]
    public void Seed_is_pinned() => Assert.Equal(15, Calc.Seed);

    [Fact]
    public void Twice_zero() => Assert.Equal(0, Calc.Twice(0));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Left_out_by_name(int n) => Assert.Equal(-1, n);

    [Fact]
    [Trait("Category", "Slow")]
    public void Left_out_by_category() => Assert.Equal(-1, Untouched.Seed + Calc.Twice(3));

    [Fact]
    [Trait("Kind", "Net")]
    public void Left_out_by_property() => Assert.Equal(-1, Untouched.Seed + Calc.Twice(3));
}

[Trait("Category", "Live")]
public class LiveTests
{
    [Fact]
    public void Left_out_with_its_class() => Assert.Equal(-1, Untouched.Seed + Calc.Twice(3));
}

public abstract class SharedTests
{
    [Fact]
    public void Left_out_where_inherited() => Assert.Equal(-1, Untouched.Seed + Calc.Twice(3));
}

public class DerivedTests : SharedTests;
