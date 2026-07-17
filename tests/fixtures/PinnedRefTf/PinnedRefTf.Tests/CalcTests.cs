using PinnedRefTf;

namespace PinnedRefTf.Tests;

public class CalcTests
{
    [Fact]
    public void Grow_adds_one()
    {
        Assert.Equal(3, Calc.Grow(2));
    }

    [Fact]
    public void AtLeast_is_inclusive()
    {
        Assert.True(Calc.AtLeast(5, 5));
        Assert.False(Calc.AtLeast(4, 5));
    }
}
