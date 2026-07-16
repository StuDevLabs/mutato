using GotoCaseConstSlot;

namespace GotoCaseConstSlot.Tests;

public class RouterTests
{
    [Fact]
    public void Zero_falls_through_goto_case_to_bump()
    {
        Assert.Equal(100, Router.Classify(0));
    }

    [Fact]
    public void Five_returns_bump()
    {
        Assert.Equal(100, Router.Classify(5));
    }

    [Fact]
    public void Other_returns_negative_one()
    {
        Assert.Equal(-1, Router.Classify(9));
    }
}
