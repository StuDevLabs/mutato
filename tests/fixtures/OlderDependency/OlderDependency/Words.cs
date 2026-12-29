using Microsoft.Extensions.Primitives;

namespace OlderDependency;

public static class Words
{
    // Killed: the tests pin it, and calling it loads the older Microsoft.Extensions.Primitives.
    public static int PaddedLength(string text) => new StringSegment(text).Length + 1;
}

public static class Seeds
{
    // A .cctor mutant, so it runs in a cold one-shot of the covering class. The tests only check Seed is non-zero, so
    // `2 - 3` survives, unless the cold process can't load the older dependency: then the test that needs it fails
    // there and scores this mutant Killed.
    public static readonly int Seed = 2 + 3;
}
