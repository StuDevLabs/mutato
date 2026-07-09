using DataTable;

namespace DataTable.Tests;

public class TablesTests
{
    [Fact]
    public void StopWords() => Assert.True(Tables.IsStop("across") && !Tables.IsStop("dog"));

    [Fact]
    public void SumFirstTwo() => Assert.Equal(3, Tables.SumFirstTwo());

    [Fact]
    public void Vowels() => Assert.Equal(2, Tables.VowelCount("hello"));

    [Fact]
    public void Pick() => Assert.Equal("cc", Tables.Pick(2));

    [Fact]
    public void Small() => Assert.True(Tables.IsSmall("y") && !Tables.IsSmall("q"));

    [Fact]
    public void SchemaType() => Assert.Equal("integer", Tables.SchemaType("int"));
}
