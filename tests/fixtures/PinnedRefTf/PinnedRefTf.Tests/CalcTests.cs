using PinnedRefTf;

namespace PinnedRefTf.Tests;

public class CalcTests
{
    [Fact]
    public void Grow_adds_one()
    {
        Assert.Equal(3, Calc.Grow(2));
    }
}
