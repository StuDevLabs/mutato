using IqEscape;

namespace IqEscape.Tests;

public class QueriesTests
{
    private static readonly Row[] Data = [new(1, 1), new(2, 3), new(4, 4)];

    [Fact]
    public void QueryableEqual_pins_the_provider_translated_predicate()
    {
        var q = new StrictQueryable<Row>(Data);
        Assert.Equal(new Row[] { new(1, 1), new(4, 4) }, Queries.QueryableEqual(q));
    }

    [Fact]
    public void EnumerableEqual_pins_the_in_memory_predicate()
    {
        Assert.Equal(new Row[] { new(1, 1), new(4, 4) }, Queries.EnumerableEqual(Data));
    }
}
