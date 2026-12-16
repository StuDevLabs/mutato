using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>
/// Trades each <see cref="FixtureScope"/> id the runtime recorded for the tests that share that fixture, before any
/// test id leaves the worker. A fixture is built again for every run of its tests, so code that ran while it was built
/// ran for each of them, and a warm run of any of them replays it. An id the host doesn't know stays a hit outside any
/// test.
/// </summary>
internal static class FixtureCredit
{
    /// <summary>What the runtime records for a hit outside any test.</summary>
    private const string OutsideAnyTest = "*";

    /// <summary><paramref name="ids"/> with each fixture scope replaced by the tests sharing the fixture.</summary>
    public static IReadOnlySet<string> Tests(ITestHost host, IReadOnlySet<string> ids)
    {
        if (!ids.Any(FixtureScope.Is))
        {
            return ids;
        }

        var tests = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            tests.UnionWith(SharingFixture(host, id) ?? [id]);
        }

        return tests;
    }

    /// <summary>The largest size each test declared, with what a fixture declared while it was built counted for each
    /// test sharing it.</summary>
    public static IReadOnlyDictionary<string, double> Envelopes(ITestHost host,
        IReadOnlyDictionary<string, double> declared)
    {
        if (!declared.Keys.Any(FixtureScope.Is))
        {
            return declared;
        }

        var envelopes = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (id, size) in declared)
        {
            foreach (var test in SharingFixture(host, id) ?? [id])
            {
                envelopes[test] = envelopes.TryGetValue(test, out var other) ? Math.Max(size, other) : size;
            }
        }

        return envelopes;
    }

    // Null for an id that isn't a fixture scope.
    private static IReadOnlyList<string>? SharingFixture(ITestHost host, string id) =>
        !FixtureScope.Is(id) ? null
            : host.TestsSharingFixture(id) is { Count: > 0 } tests ? tests
                : [OutsideAnyTest];
}
