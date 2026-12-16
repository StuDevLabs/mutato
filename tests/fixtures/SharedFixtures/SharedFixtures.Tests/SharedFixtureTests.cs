using SharedFixtures;

namespace SharedFixtures.Tests;

// xUnit builds a class fixture before the class's first test starts, with no test case running, and builds it again
// for every run of the class's tests. The tests mostly read what it built.
public sealed class SchemaFixture
{
    public Column Column { get; } = Schema.Build();
}

public sealed class SchemaTests(SchemaFixture fixture) : IClassFixture<SchemaFixture>
{
    [Fact]
    public void Name_is_order_ref() => Assert.Equal("order_ref", fixture.Column.Name);

    // Also runs Configure itself, so its mutants are reached both while the fixture is built and in this test.
    [Fact]
    public void Column_is_built() => Assert.NotNull(Schema.Build());
}

// The same for a collection fixture, which every class in the collection shares.
public sealed class CatalogFixture
{
    public int Items { get; } = Catalog.Seed(3);
}

[CollectionDefinition("Catalog")]
public sealed class CatalogCollection : ICollectionFixture<CatalogFixture>;

[Collection("Catalog")]
public sealed class CatalogTests(CatalogFixture fixture)
{
    [Fact]
    public void Catalog_is_seeded() => Assert.True(fixture.Items > 0);
}

[Collection("Catalog")]
public sealed class StockTests(CatalogFixture fixture)
{
    [Fact]
    public void Six_items_are_in_stock() => Assert.Equal(6, fixture.Items);
}

// A class fixture over code that builds once per process.
public sealed class CachedFixture
{
    public Column Column { get; } = CachedSchema.Get();
}

public sealed class CachedTests(CachedFixture fixture) : IClassFixture<CachedFixture>
{
    [Fact]
    public void Name_is_cached_ref() => Assert.Equal("cached_ref", fixture.Column.Name);
}
