using GeneratedCodeExclusion;

namespace GeneratedCodeExclusion.Tests;

public class ExclusionTests
{
    [Fact]
    public void Add_sums() => Assert.Equal(5, Calc.Add(2, 3));

    [Fact]
    public void Scale_multiplies() => Assert.Equal(8, Widgets.Scale(2));

    [Fact]
    public void Twice_doubles() => Assert.Equal(6, Shortcuts.Twice(3));

    [Fact]
    public void Negate_flips_sign() => Assert.Equal(-4, Bundled.Negate(4));

    [Fact]
    public void IsPositive_checks_sign()
    {
        Assert.True(Legacy.IsPositive(1));
        Assert.False(Legacy.IsPositive(-1));
    }
}
