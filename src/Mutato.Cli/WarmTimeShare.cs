namespace Mutato.Cli;

/// <summary>
/// Which tests the warm sweep's predicted time goes to (#573). A warm mutant runs every test that covers it, so a
/// test costs its measured baseline once per mutant it covers: CsvHelper's <c>FuzzTests</c> and Markdig's nesting
/// stress test each covered most of their library's mutants and dominated warm time, and in the Nov 2026 OSS sweep
/// they had to be found by stack-sampling a worker. The run names them after the coverage pass instead, with the
/// <c>--exclude-test-class</c> that leaves them out.
/// <para>
/// The share is of the PREDICTION (<see cref="SweepBudget.PredictedMs"/>: summed baselines plus per-test dispatch),
/// which charges every covering test to every mutant. A killed mutant stops at its first failing test, and covering
/// tests run fastest-first, so a slow test's real share is lower where most of what it covers dies to a faster one.
/// It is what the mutants that survive pay in full.
/// </para>
/// </summary>
internal static class WarmTimeShare
{
    /// <summary>The share a test needs before the run names any: below it no single test stands out, and a note
    /// naming the top three of an even spread would be noise.</summary>
    internal const double NameAbove = 0.20;
    /// <summary>The least share a test named alongside one over <see cref="NameAbove"/> holds.</summary>
    internal const double NameAlongside = 0.05;

    /// <param name="Uid">The test.</param>
    /// <param name="CaseMs">Its measured baseline.</param>
    /// <param name="Mutants">How many warm mutants it covers.</param>
    /// <param name="Share">Its <c>CaseMs × Mutants</c> over the whole predicted warm time.</param>
    internal sealed record Entry(string Uid, double CaseMs, int Mutants, double Share);

    /// <summary>The <paramref name="count"/> measured tests with the largest share of the predicted warm time,
    /// largest first.</summary>
    /// <param name="coveringSets">Each warm mutant's covering tests, for the mutants the sweep runs.</param>
    public static IReadOnlyList<Entry> Top(IEnumerable<IReadOnlyList<string>> coveringSets,
        IReadOnlyDictionary<string, double> caseMs, double perTestMs, int count)
    {
        var mutantsOf = new Dictionary<string, int>(StringComparer.Ordinal);
        double total = 0;
        foreach (var set in coveringSets)
        {
            foreach (var uid in set)
            {
                total += caseMs.GetValueOrDefault(uid) + perTestMs;
                mutantsOf[uid] = mutantsOf.GetValueOrDefault(uid) + 1;
            }
        }

        if (total <= 0)
        {
            return [];
        }

        return mutantsOf
            .Where(kv => caseMs.TryGetValue(kv.Key, out var ms) && ms > 0)
            .Select(kv => new Entry(kv.Key, caseMs[kv.Key], kv.Value, caseMs[kv.Key] * kv.Value / total))
            .OrderByDescending(e => e.Share)
            .ThenBy(e => e.Uid, StringComparer.Ordinal)
            .Take(count)
            .ToList();
    }

    /// <summary>The entries worth a note: none unless the largest holds over <see cref="NameAbove"/>, and then the
    /// ones holding at least <see cref="NameAlongside"/>.</summary>
    public static IReadOnlyList<Entry> WorthNaming(IReadOnlyList<Entry> top) =>
        top.Count > 0 && top[0].Share > NameAbove ? top.Where(e => e.Share >= NameAlongside).ToList() : [];

    /// <summary>The note naming the tests worth naming in <paramref name="top"/>, and the flag that leaves them out;
    /// null when none is.</summary>
    public static string? Note(IReadOnlyList<Entry> top, CoverageData coverage)
    {
        var named = WorthNaming(top);
        if (named.Count == 0)
        {
            return null;
        }

        var lines = new List<string>
        {
            $"  slow tests: {named.Count} test(s) hold {named.Sum(e => e.Share) * 100:F0}% of the predicted warm time "
            + "(each test costs its baseline once per mutant it covers):",
        };
        lines.AddRange(named.Select(e =>
            $"    {e.Share * 100,3:F0}%  {coverage.Names.NameOf(e.Uid)}  ({e.CaseMs / 1000:F2}s × {e.Mutants} mutants)"));
        lines.Add(ExcludePattern(named.Select(e => e.Uid), coverage) is { } pattern
            ? $"    a shorter run leaves them out: --exclude-test-class {pattern}"
            : "    a shorter run leaves their classes out with --exclude-test-class");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>The <c>--exclude-test-class</c> value that leaves these tests out: each one's class, once, in order,
    /// spelled as <see cref="TestSelection"/> matches it. Null when no test's class is known.</summary>
    public static string? ExcludePattern(IEnumerable<string> uids, CoverageData coverage)
    {
        var classes = uids.Select(u => ClassOf(u, coverage))
            .OfType<string>()
            .Select(TestSelection.Normalize)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return classes.Count == 0 ? null : string.Join(',', classes);
    }

    /// <summary>The class a test belongs to: what its host said in the coverage pass, else what its display name or
    /// uid reads as when qualified (<c>Ns.Class.Method(…)</c>). A bare method name or an opaque uid says nothing.
    /// </summary>
    private static string? ClassOf(string uid, CoverageData coverage) =>
        coverage.Classes.GetValueOrDefault(uid)
        ?? TestSelection.ClassOfQualifiedName(coverage.Names.NameOf(uid))
        ?? TestSelection.ClassOfQualifiedName(uid);
}
