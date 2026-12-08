namespace Mutato.Cli;

/// <summary>
/// A second unmutated pass whose failures all fall in a class or two (#685): the leak is confined to the tests that
/// failed as far as the run can see, so the mutants those tests cover are the most at risk: a warm lane can fail them on
/// its own, with no mutant active. No other test failed the second run, though a leak that only shows in another
/// order would not be seen; the run says "most at risk", not "only". SmartFormat's two failing tests,
/// each re-adding a key to a static dictionary, made the run say "NO verdict in this run is reproducible" while ground
/// truth agreed with it everywhere but the static cache.
/// <para>
/// Contained means at most <see cref="ContainedAtMost"/> classes, with every failed test's class known, each failed test
/// listed once and run by the first pass, and every test of the first pass accounted for in the second, and no more. Anything else
/// (a third class, a test whose class can't be told, a pass that ran fewer tests, a failure listed twice or one the
/// first pass never ran, more failures than the worker lists) keeps the strong wording: the state spreads, or the run
/// can't tell that it doesn't.
/// </para>
/// </summary>
/// <param name="Classes">The failed tests' classes, as <c>--exclude-test-class</c> takes them, with how many failed in
/// each; most failures first.</param>
/// <param name="Tests">How many tests failed.</param>
/// <param name="Mutants">How many mutants the failed tests cover in the coverage pass.</param>
/// <param name="Covered">How many mutants any test covers.</param>
internal sealed record RecheckLeak(IReadOnlyList<(string Class, int Tests)> Classes, int Tests, int Mutants,
    int Covered)
{
    /// <summary>The most classes a leak can fail in and still read as confined to them. A class is the unit
    /// <c>--exclude-test-class</c> takes, so one or two is a short flag and a fix in one or two files; past that, the
    /// state is shared widely enough that the run says nothing about it is reproducible.</summary>
    internal const int ContainedAtMost = 2;

    /// <summary>The <c>--exclude-test-class</c> value that leaves the classes out, quoted as one shell argument where a
    /// class name holds anything a shell reads (<see cref="ProjectPicker.Quote(string)"/>).</summary>
    public string Exclude => ProjectPicker.Quote(string.Join(',', Classes.Select(c => c.Class)));

    /// <summary>The leak the second pass found, when it is confined (see the type); null otherwise, or when the pass
    /// was clean, didn't run, or its files can't be read.</summary>
    /// <param name="firstPassed">The first pass's passed count.</param>
    /// <param name="recheckFile">The second pass's coverage file; its <c>.failed</c> sidecar lists the failed tests
    /// (<see cref="WorkerProtocol.WriteRecheck"/>).</param>
    /// <param name="covFile">The coverage pass's file, for which mutants each test covers and the tests' classes.</param>
    internal static RecheckLeak? Read(int firstPassed, RecheckResult? recheck, string? recheckFile, string? covFile)
    {
        if (recheck is not { Unsupported: false, Failed: > 0 } r || r.Passed + r.Failed != firstPassed
            || recheckFile is null || covFile is null || !File.Exists(recheckFile + ".failed") || !File.Exists(covFile))
        {
            return null;
        }

        try
        {
            var rows = File.ReadLines(recheckFile + ".failed")
                .Where(l => l.Length > 0)
                .Select(l => l.Split('\t', 2))
                .ToList();
            // One row per failed test, each a test the first pass ran: a repeat, or a test the coverage pass never saw,
            // says the two passes didn't run the same suite.
            if (rows.Count != r.Failed || rows
                    .Select(row => row[0])
                    .Distinct(StringComparer.Ordinal)
                    .Count() != rows.Count)
            {
                return null;
            }

            var coverage = CoverageMap.Load(covFile);
            var firstPass = coverage.Names.Uids.Concat(coverage.CaseMs.Keys).Concat(
                    coverage.Map.Values.SelectMany(u => u))
                .ToHashSet(StringComparer.Ordinal);
            if (rows.Any(row => !firstPass.Contains(row[0])))
            {
                return null;
            }
            var failed = rows.Select(row => (Uid: row[0], Class: row.Length > 1 && row[1].Length > 0
                    ? TestSelection.Normalize(row[1])
                    : WarmTimeShare.ClassOf(row[0], coverage)))
                .ToList();
            if (failed.Any(f => f.Class is null))
            {
                return null;
            }

            var classes = failed.GroupBy(f => f.Class!, StringComparer.Ordinal)
                .Select(g => (Class: g.Key, Tests: g.Count()))
                .OrderByDescending(c => c.Tests)
                .ThenBy(c => c.Class, StringComparer.Ordinal)
                .ToList();
            if (classes.Count > ContainedAtMost)
            {
                return null;
            }

            var uids = failed.Select(f => f.Uid).ToHashSet(StringComparer.Ordinal);
            return new RecheckLeak(classes, failed.Count,
                coverage.Map.Count(kv => kv.Value.Any(uids.Contains)),
                coverage.Map.Count(kv => kv.Value.Length > 0));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Delete the <c>.failed</c> sidecar once <see cref="Read"/> has taken what it needs: it names the failed
    /// tests, and nothing else reads it. Best-effort: a file that can't be deleted costs nothing but the disk it holds.
    /// </summary>
    internal static void Discard(string? recheckFile)
    {
        if (recheckFile is null)
        {
            return;
        }

        try
        {
            File.Delete(recheckFile + ".failed");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>"CommonLanguagesTimeTextInfoTests (1 test) and TimeFormatterTests (1 test)".</summary>
    public string Named() => string.Join(" and ",
        Classes.Select(c => $"{c.Class} ({c.Tests} test{(c.Tests == 1 ? "" : "s")})"));
}
