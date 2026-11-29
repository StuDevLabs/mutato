namespace SiblingProjects.Tests;

public class CalcTests
{
    [Fact]
    public void Ten_grows_by_one()
    {
        Assert.Equal(3, Ten.Calc.Grow(2));
    }

    [Fact]
    public void Eight_grows_by_one()
    {
        Assert.Equal(3, Eight.Calc.Grow(2));
    }
}
