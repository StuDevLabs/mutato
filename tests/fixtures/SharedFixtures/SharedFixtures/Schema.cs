namespace SharedFixtures;

public sealed class Column
{
    public string? Name
    {
        get; set;
    }

    public bool Required
    {
        get; set;
    }
}

// Runs only while a class fixture builds the schema, as an EF Core IEntityTypeConfiguration<T>.Configure runs only while
// the model is built: no test calls it, and the tests read what the fixture built.
public static class Schema
{
    public static Column Build()
    {
        var column = new Column();
        Configure(column);
        return column;
    }

    private static void Configure(Column column)
    {
        // A test pins the name: '"order_ref"' -> '""' is killed.
        column.Name = "order_ref";
        // No test reads it: 'true' -> 'false' is an honest survivor.
        column.Required = true;
    }
}

// Runs only while a collection fixture seeds the catalog.
public static class Catalog
{
    // Pinned by a class in the collection other than the first one to run: '*' -> '/' is killed.
    public static int Seed(int items) => items * 2;
}
