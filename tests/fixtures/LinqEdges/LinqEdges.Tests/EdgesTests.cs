using LinqEdges;

namespace LinqEdges.Tests;

public class EdgesTests
{
    [Fact]
    public void HasItems_pins_empty_and_nonempty()
    {
        Assert.False(Edges.HasItems([]));
        Assert.True(Edges.HasItems([1]));
    }

    [Fact]
    public void HasPositive_pins_the_predicate()
    {
        Assert.True(Edges.HasPositive([-1, 1]));
        Assert.False(Edges.HasPositive([-1, -2]));
    }

    [Fact]
    public void HowMany_pins_count()
    {
        Assert.Equal(2, Edges.HowMany([4, 5]));
        Assert.Equal(0, Edges.HowMany([]));
    }

    [Fact]
    public void Describe_pins_the_distant_use()
    {
        Assert.Equal("n=2", Edges.Describe([4, 5]));
    }

    [Fact]
    public void FirstBig_pins_first_not_last()
    {
        Assert.Equal(20, Edges.FirstBig([1, 20, 30]));
    }
}
