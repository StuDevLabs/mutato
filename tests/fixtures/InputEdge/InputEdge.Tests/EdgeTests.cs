using System.Text.RegularExpressions;
using InputEdge;

namespace InputEdge.Tests;

public class EdgeTests
{
    // Cover Ordinary so its mutants have a killing test (and the baseline is meaningfully green).
    [Fact]
    public void Add_sums()
    {
        Assert.Equal(5, Ordinary.Add(2, 3));
    }

    [Fact]
    public void IsPositive_discriminates()
    {
        Assert.True(Ordinary.IsPositive(1));
        Assert.False(Ordinary.IsPositive(0));
        Assert.False(Ordinary.IsPositive(-1));
    }

    // Touch the C#-14 edge shapes so the pristine + instrumented assemblies must both run them.
    [Fact]
    public void Edges_shapes_behave()
    {
        Assert.True(Edges.Matcher("bc").IsMatch("abc"));
    }
}
