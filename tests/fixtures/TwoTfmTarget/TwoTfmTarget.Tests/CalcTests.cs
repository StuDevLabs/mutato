using TwoTfmTarget;

namespace TwoTfmTarget.Tests;

public class CalcTests
{
    [Fact]
    public void Tenfold_multiplies_by_ten()
    {
        Assert.Equal(30, Calc.Tenfold(3));
    }

    [Fact]
    public void Grow_adds_one()
    {
        Assert.Equal(3, Calc.Grow(2));
    }
}
