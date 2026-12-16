namespace SharedFixtures;

// Builds its column once per process and keeps it, as EF Core keeps a context's model: a fixture built again reads the
// first build, so a warm run never runs Configure with its mutant active.
public static class CachedSchema
{
    private static readonly object Gate = new();
    private static Column? built;

    public static Column Get()
    {
        lock (Gate)
        {
            if (built is null)
            {
                var column = new Column();
                Configure(column);
                built = column;
            }

            return built;
        }
    }

    private static void Configure(Column column)
    {
        // A test pins it: '"cached_ref"' -> '""' is killed, by a run where the mutant is active before the first build.
        column.Name = "cached_ref";
    }
}
