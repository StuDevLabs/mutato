using StaticInitHelper;

namespace StaticInitHelper.Tests;

public class TagsTests
{
    [Fact]
    public void Bold_maps_in_both_tables()
    {
        Assert.Equal("**", Tags.Table(tables: false)["b"]);
        Assert.Equal("**", Tags.Table(tables: true)["b"]);
    }

    [Fact]
    public void Table_maps_only_when_tables_are_converted()
    {
        Assert.Equal("|", Tags.Table(tables: true)["table"]);
        Assert.False(Tags.Table(tables: false).ContainsKey("table"));
    }
}

public class UnitsTests
{
    [Fact]
    public void Unit_reads_as_empty_parens() => Assert.Equal("()", Units.Label());
}
