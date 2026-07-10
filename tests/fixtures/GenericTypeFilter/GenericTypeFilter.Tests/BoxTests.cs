using GenericTypeFilter;

namespace GenericTypeFilter.Tests;

public class BoxTests
{
    [Fact]
    public void Grow_adds_one()
    {
        var b = new Box<string> { Count = 2 };
        Assert.Equal(3, b.Grow());
    }

    [Fact]
    public void AtLeast_is_inclusive()
    {
        var b = new Box<string> { Count = 5 };
        Assert.True(b.AtLeast(5));
        Assert.False(b.AtLeast(6));
    }

    [Fact]
    public void Plain_double()
    {
        Assert.Equal(6, Plain.Double(3));
    }
}
