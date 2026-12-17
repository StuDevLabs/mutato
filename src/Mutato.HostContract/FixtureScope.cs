namespace Mutato.HostContract;

/// <summary>
/// What a driver's current-test resolver answers for code that runs while xUnit builds or disposes a class or
/// collection fixture, when no test case is running: an id standing for the tests that share the fixture, never a test
/// uid. Every run of those tests builds the fixture again, so the code it runs belongs to each of them. The worker
/// trades the id for those tests before any test id leaves its process.
/// </summary>
public static class FixtureScope
{
    /// <summary>Starts every fixture scope's id, and no test uid.</summary>
    public const string Prefix = "fixture:";

    public static bool Is(string id) => id.StartsWith(Prefix, StringComparison.Ordinal);
}
