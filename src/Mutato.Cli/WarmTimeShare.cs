namespace Mutato.Cli;

/// <summary>
/// Which tests the warm sweep's predicted time goes to (#573). A warm mutant runs every test that covers it, so a
/// test costs its measured baseline once per mutant it covers: CsvHelper's <c>FuzzTests</c> and Markdig's nesting
/// stress test each covered most of their library's mutants and dominated warm time, and in the Nov 2026 OSS sweep
/// they had to be found by stack-sampling a worker. The run names them after the coverage pass instead, with the
/// <c>--exclude-test-class</c> that leaves them out.
/// <para>
/// Ranked by CLASS, the unit <c>--exclude-test-class</c> takes. Per test, CsvHelper shows nothing: each seeded theory
/// row is its own test and none holds more than 5% of the warm time, while two classes of them hold 76%
/// (<c>SeparatorStreamTests</c> 50%, <c>FuzzTests</c> 26%). A test whose class can't be told ranks on its own.
/// </para>
/// <para>
/// Named only when SLOW as well as large (<see cref="SlowRunMs"/>). A large share alone is no reason to leave a class
/// out: Scriban's <c>TestParser</c> holds a third of its warm time at 2.5 ms a covering run, because it covers most
/// of the parser, and excluding it would leave the parser untested. CsvHelper's two classes cost seconds a run.
/// </para>
/// <para>
/// The share is of the PREDICTION (<see cref="SweepBudget.PredictedMs"/>: summed baselines plus per-test dispatch),
/// which charges every covering test to every mutant. A killed mutant stops at its first failing test, and covering
/// tests run fastest-first, so a slow test's real share is lower where most of what it covers dies to a faster one.
/// It is what the mutants that survive pay in full.
/// </para>
/// </summary>
internal static class WarmTimeShare
{
    /// <summary>The share the largest slow group needs before the run names any: below it nothing stands out, and a
    /// note naming the top three of an even spread would be noise.</summary>
    internal const double NameAbove = 0.20;
    /// <summary>The least share a group named alongside one over <see cref="NameAbove"/> holds.</summary>
    internal const double NameAlongside = 0.05;
    /// <summary>What a group's tests must average per covering run to be named: slow enough that each mutant waits on
    /// it visibly. A judgment call, set between Scriban's slowest large class (~45 ms) and CsvHelper's (seconds).
    /// </summary>
    internal const double SlowRunMs = 100;
    /// <summary>The most groups a note names.</summary>
    internal const int NameAtMost = 3;

    /// <summary>A class's tests, or one test whose class is unknown, and their share of the predicted warm time.
    /// </summary>
    /// <param name="Class">The class, spelled as <c>--exclude-test-class</c> matches it; null for a lone test whose
    /// class is unknown.</param>
    /// <param name="Costliest">The group's test with the largest share.</param>
    /// <param name="CostliestMs">Its measured baseline.</param>
    /// <param name="CostliestMutants">How many warm mutants it covers.</param>
    /// <param name="Tests">How many of the group's tests cover a warm mutant.</param>
    /// <param name="Share">The group's summed <c>baseline × mutants covered</c> over the whole predicted warm time.
    /// </param>
    /// <param name="RunMs">What the group's tests average per covering run: its time over the mutant-test pairs it
    /// accounts for.</param>
    internal sealed record Group(string? Class, string Costliest, double CostliestMs, int CostliestMutants, int Tests,
        double Share, double RunMs);

    /// <summary>Every group, by its share of the predicted warm time, largest first. Only measured tests count
    /// toward a group.</summary>
    /// <param name="coveringSets">Each warm mutant's covering tests, for the mutants the sweep runs.</param>
    /// <param name="classOf">A test's class (see <see cref="ClassOf"/>), or null when it can't be told.</param>
    public static IReadOnlyList<Group> Top(IEnumerable<IReadOnlyList<string>> coveringSets,
        IReadOnlyDictionary<string, double> caseMs, double perTestMs, Func<string, string?> classOf)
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
            .Select(kv => (Uid: kv.Key, Ms: caseMs[kv.Key], Mutants: kv.Value, Class: classOf(kv.Key)))
            // A lone test whose class is unknown is a group of its own, keyed so it can't meet a class name.
            .GroupBy(t => t.Class ?? "\0" + t.Uid, StringComparer.Ordinal)
            .Select(g =>
            {
                var costliest = g.OrderByDescending(t => t.Ms * t.Mutants).ThenBy(t => t.Uid, StringComparer.Ordinal)
                    .First();
                var ms = g.Sum(t => t.Ms * t.Mutants);
                return new Group(costliest.Class, costliest.Uid, costliest.Ms, costliest.Mutants, g.Count(), ms / total,
                    ms / g.Sum(t => t.Mutants));
            })
            .OrderByDescending(g => g.Share)
            .ThenBy(g => g.Class ?? g.Costliest, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The groups worth a note, from <paramref name="ranked"/> (largest share first): the slow ones
    /// (<see cref="SlowRunMs"/>) holding at least <see cref="NameAlongside"/>, at most <see cref="NameAtMost"/>, and
    /// none unless the first holds over <see cref="NameAbove"/>.</summary>
    public static IReadOnlyList<Group> WorthNaming(IReadOnlyList<Group> ranked)
    {
        var slow = ranked.Where(g => g.RunMs >= SlowRunMs && g.Share >= NameAlongside).Take(NameAtMost).ToList();
        return slow.Count > 0 && slow[0].Share > NameAbove ? slow : [];
    }

    /// <summary>The note naming the groups worth naming in <paramref name="top"/>, and the flag that leaves them out;
    /// null when none is.</summary>
    public static string? Note(IReadOnlyList<Group> top, TestNames names)
    {
        var named = WorthNaming(top);
        if (named.Count == 0)
        {
            return null;
        }

        var lines = new List<string>
        {
            $"  slow tests: {named.Sum(g => g.Share) * 100:F0}% of the predicted warm time is in tests averaging over "
            + $"{SlowRunMs / 1000:0.0#}s a run (a test costs its baseline once per mutant it covers):",
        };
        foreach (var g in named)
        {
            var cost = $"({g.CostliestMs / 1000:F2}s × {g.CostliestMutants} mutants)";
            var name = names.NameOf(g.Costliest);
            lines.Add(g.Class is null
                ? $"    {g.Share * 100,3:F0}%  {name} {cost}"
                : $"    {g.Share * 100,3:F0}%  {g.Class}: {g.Tests} test{(g.Tests == 1 ? "" : "s")}, {g.RunMs / 1000:F2}s a run; "
                + $"costliest {WithoutClass(name, g.Class)} {cost}");
        }

        // The flag can only leave out what has a class; a test whose host didn't say is named, not excluded.
        var classes = named.Select(g => g.Class).OfType<string>().ToList();
        var unknown = named.Where(g => g.Class is null).Select(g => names.NameOf(g.Costliest)).ToList();
        lines.Add(classes.Count == 0
            ? "    a shorter run leaves their classes out with --exclude-test-class"
            : unknown.Count == 0
                ? $"    a shorter run leaves them out: --exclude-test-class {string.Join(',', classes)}"
                : $"    a shorter run leaves the named classes out: --exclude-test-class {string.Join(',', classes)} "
                + $"({string.Join(", ", unknown)}'s class wasn't reported; find it to leave "
                + $"{(unknown.Count == 1 ? "that test" : "those tests")} out too)");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>The class a test belongs to, spelled as <see cref="TestSelection"/> matches it: what its host said in
    /// the coverage pass, else what its display name or uid reads as when qualified (<c>Ns.Class.Method(…)</c>, the
    /// TUnit direct host's <c>Ns.Class.Method#0</c>). A bare method name or an opaque uid says nothing.</summary>
    public static string? ClassOf(string uid, CoverageData coverage) =>
        (coverage.Classes.GetValueOrDefault(uid)
            ?? TestSelection.ClassOfQualifiedName(coverage.Names.NameOf(uid))
            ?? TestSelection.ClassOfQualifiedName(uid)) is { } cls
            ? TestSelection.Normalize(cls)
            : null;

    private static string WithoutClass(string name, string cls) =>
        name.StartsWith(cls + ".", StringComparison.Ordinal) ? name[(cls.Length + 1)..] : name;
}
