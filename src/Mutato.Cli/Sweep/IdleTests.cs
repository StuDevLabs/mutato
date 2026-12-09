using Mutato.Cli.Coverage;
using Mutato.Cli.History;

namespace Mutato.Cli.Sweep;

/// <summary>
/// The test classes that reach none of the run's mutants: no mutant's covering tests in the coverage pass name any of
/// their tests. No warm run runs them, so <see cref="WarmTimeShare"/> never sees them, yet the coverage pass and every
/// cold one-shot run the whole suite, them included.
/// <para>
/// Grouped by CLASS, as <see cref="WarmTimeShare"/> ranks, because <c>--exclude-test-class</c> takes a class: a class
/// with any test that reaches a mutant is not idle, since leaving it out would leave that mutant's test out too. A
/// test whose class can't be told is a group of its own.
/// </para>
/// <para>
/// A slow group holding a large share of the coverage pass is named, with the flag that leaves it out
/// (<see cref="Note"/>). Reaching no mutant is not proof it can't kill one: a static initializer's mutant changes state
/// that a test can read without running any mutated code.
/// </para>
/// </summary>
internal static class IdleTests
{
    /// <summary>What a group's tests must take, summed over the coverage pass, to be named: enough that a cold run
    /// waits on it visibly. A judgment call.</summary>
    internal const double SlowMs = 500;
    /// <summary>The share of the coverage pass's wall a group must hold to be named.</summary>
    internal const double NameAbove = 0.20;
    /// <summary>What a group must take to be named in a run with no cold one-shot, where it costs only the coverage
    /// pass.</summary>
    internal const double NameWithoutColdMs = 5_000;
    /// <summary>The most groups a note names.</summary>
    internal const int NameAtMost = 3;

    /// <param name="Class">The class, spelled as <c>--exclude-test-class</c> matches it; null for a lone test whose
    /// class is unknown.</param>
    /// <param name="Uids">The group's measured tests.</param>
    /// <param name="Ms">Their summed baselines.</param>
    /// <param name="Slowest">The group's slowest test.</param>
    /// <param name="SlowestMs">Its baseline.</param>
    internal sealed record Group(
        string? Class,
        IReadOnlyList<string> Uids,
        double Ms,
        string Slowest,
        double SlowestMs);

    /// <summary>Every idle group with a measured test, slowest first.</summary>
    /// <param name="caseMs">Each test's baseline in the coverage pass.</param>
    /// <param name="coveringSets">Each mutant's covering tests, from the coverage pass.</param>
    /// <param name="classOf">A test's class (see <see cref="WarmTimeShare.ClassOf"/>), or null when it can't be told.
    /// </param>
    public static IReadOnlyList<Group> Find(IReadOnlyDictionary<string, double> caseMs,
        IEnumerable<IReadOnlyList<string>> coveringSets, Func<string, string?> classOf)
    {
        var reached = coveringSets.SelectMany(s => s).Where(u => u != CoverageMap.Sentinel)
            .ToHashSet(StringComparer.Ordinal);
        var reachedClasses = reached.Select(classOf).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return caseMs
            .Where(kv => !reached.Contains(kv.Key))
            .Select(kv => (Uid: kv.Key, Ms: Math.Max(0, kv.Value), Class: classOf(kv.Key)))
            .Where(t => t.Class is null || !reachedClasses.Contains(t.Class))
            // A lone test whose class is unknown is a group of its own, keyed so it can't meet a class name.
            .GroupBy(t => t.Class ?? "\0" + t.Uid, StringComparer.Ordinal)
            .Select(g =>
            {
                var tests = g.OrderBy(t => t.Uid, StringComparer.Ordinal).ToList();
                var slowest = tests.MaxBy(t => t.Ms);
                return new Group(slowest.Class, [.. tests.Select(t => t.Uid)], tests.Sum(t => t.Ms), slowest.Uid,
                    slowest.Ms);
            })
            .OrderByDescending(g => g.Ms)
            .ThenBy(g => g.Class ?? g.Slowest, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The groups worth a note: slow (<see cref="SlowMs"/>), holding over <see cref="NameAbove"/> of the
    /// coverage pass's wall, and, in a run with no cold one-shot, over <see cref="NameWithoutColdMs"/>; at most
    /// <see cref="NameAtMost"/>.</summary>
    public static IReadOnlyList<Group> WorthNaming(IReadOnlyList<Group> groups, double suiteWallMs, bool coldRuns) =>
        suiteWallMs <= 0
            ? []
            : [.. groups.Where(g => g.Ms >= SlowMs && g.Ms >= NameAbove * suiteWallMs
                && (coldRuns || g.Ms >= NameWithoutColdMs)).Take(NameAtMost)];

    /// <summary>The note naming the groups worth naming in <paramref name="groups"/>, and the flag that leaves them out;
    /// null when none is.</summary>
    /// <param name="suiteWallMs">The coverage pass's wall.</param>
    /// <param name="coldRuns">Whether the run has cold one-shots, each of which runs these tests.</param>
    public static string? Note(IReadOnlyList<Group> groups, double suiteWallMs, bool coldRuns,
        TestNames names)
    {
        var named = WorthNaming(groups, suiteWallMs, coldRuns);
        if (named.Count == 0)
        {
            return null;
        }

        var share = named.Sum(g => g.Ms) / suiteWallMs;
        var lines = new List<string>
        {
            $"  slow tests: {Math.Min(share, 1) * 100:F0}% of the coverage pass is in tests that reach no mutant"
            + (coldRuns
                ? ", yet every cold full-suite run runs them too"
                : "") + ":",
        };
        foreach (var g in named)
        {
            var slowest = names.NameOf(g.Slowest);
            lines.Add(g.Class is null
                ? $"    {g.Ms / 1000,5:F2}s  {slowest}"
                : $"    {g.Ms / 1000,5:F2}s  {g.Class}: {g.Uids.Count} test{(g.Uids.Count == 1 ? "" : "s")}; "
                + $"slowest {WithoutClass(slowest, g.Class)} ({g.SlowestMs / 1000:F2}s)");
        }

        var classes = named.Select(g => g.Class).OfType<string>().ToList();
        var unknown = named.Where(g => g.Class is null).Select(g => names.NameOf(g.Slowest)).ToList();
        lines.Add(classes.Count == 0
            ? "    a shorter run leaves their classes out with --exclude-test-class"
            : unknown.Count == 0
                ? $"    a shorter run leaves them out: --exclude-test-class {string.Join(',', classes)}"
                : $"    a shorter run leaves the named classes out: --exclude-test-class {string.Join(',', classes)} "
                + $"({string.Join(", ", unknown)}'s class wasn't reported; find it to leave "
                + $"{(unknown.Count == 1 ? "that test" : "those tests")} out too)");
        return string.Join(Environment.NewLine, lines);
    }

    private static string WithoutClass(string name, string cls) =>
        name.StartsWith(cls + ".", StringComparison.Ordinal) ? name[(cls.Length + 1)..] : name;
}
