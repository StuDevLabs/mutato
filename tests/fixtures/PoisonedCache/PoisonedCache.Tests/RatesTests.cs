using PoisonedCache;

namespace PoisonedCache.Tests;

public class RatesTests
{
    // Covers Scale through the cached table and Lookup's guard. Fails for every later mutant once a Scale
    // mutant built the table.
    [Fact]
    public void Lookup_reads_the_table()
    {
        Assert.Equal(3, Rates.Lookup(0));
        Assert.Equal(6, Rates.Lookup(1));
    }

    // Covers Scale without pinning it, so a Scale mutant has two covering tests and runs first in a lane (the
    // longest budget), and only Lookup_reads_the_table kills it: that run builds the table under the mutant.
    [Fact]
    public void Scale_returns()
    {
        Assert.NotEqual(int.MinValue, Rates.Scale(4));
    }
}
