namespace Mutato.Cli;

/// <summary>
/// The cold probe's decisions that need no worker: which of a cold mutant's tests it tries and in what order, how
/// much of a cold run one try may spend, how long a probe worker may take to start, and when the probe stops trying.
/// The probe itself is <c>WarmSweep.ProbeColdAsync</c>.
/// <para>
/// Every bound here only sends a mutant on to its cold run, which decides it as it would without the probe. A bound
/// that is too tight costs the time the probe would have saved, never a verdict.
/// </para>
/// </summary>
internal static class ColdProbePlan
{
    /// <summary>How many fresh-worker starts a cold run must cost, by its estimate, before the probe tries it. Higher
    /// than a known killer's 12: a try costs three to five starts (the set, the unmutated check, the confirm) and
    /// misses more often, and a miss delays the cold run that decides. Kevlar's cold runs cost 70–104 starts, a kill
    /// usually late in the suite, and the probe took 46% off its CPU. Polly's cost 25–30 and its cold kills stop at
    /// the first failure about a second in, so trying first only delayed its longest cold run: +3.5 s of 24. Dekaf's
    /// cost ~53 and lunr-core's 11–17.</summary>
    public const double PayoffStarts = 40;

    /// <summary>How many probe misses it takes, with more misses than kills, to stop probing for the rest of the run:
    /// on a suite whose cold mutants mostly survive, each try is a worker spent before the cold run decides anyway.
    /// Dekaf's resilience suite stops after 11 tries at its 201 cold mutants.</summary>
    public const int ShelveAfter = 8;

    /// <summary>How many times one mutant's remaining tests run together, each time without the test whose failure
    /// stopped the last run because it fails alone with no mutant active.</summary>
    public const int SetRuns = 3;

    /// <summary>The share of a cold run's estimated time the tests run together may add up to, by their times in the
    /// coverage pass. A miss costs that try and then the cold run, so a set that is most of the suite would nearly
    /// double what a surviving cold mutant costs.</summary>
    public const double SetShare = 0.5;

    /// <summary>The least a probe worker is given to start. Kevlar's workers start in 0.3 s at the median and 1.1 s
    /// at worst, at 16 lanes.</summary>
    public const int ReadyFloorMs = 10_000;

    /// <summary>A probe worker's start budget, in multiples of the run's first worker start.</summary>
    public const int ReadyPerFirstStart = 20;

    /// <summary>Whether the probe has missed often enough, and more often than it killed, to stop.</summary>
    public static bool Shelved(int misses, int kills) => misses >= ShelveAfter && misses > kills;

    /// <summary>The order to try <paramref name="tests"/> in: the ones that have killed most mutants of the type this
    /// run first, then the fastest, by name to break ties. <paramref name="skip"/> drops tests that can't decide a
    /// kill: those already seen failing alone with no mutant active.</summary>
    public static string[] Rank(IEnumerable<string> tests, Func<string, int> kills,
        IReadOnlyDictionary<string, double> caseMs, Func<string, bool> skip) =>
        tests
            .Where(u => !skip(u))
            .OrderByDescending(kills)
            .ThenBy(u => caseMs.GetValueOrDefault(u))
            .ThenBy(u => u, StringComparer.Ordinal)
            .ToArray();

    /// <summary>The front of <paramref name="ranked"/> whose coverage-pass times fit in <see cref="SetShare"/> of
    /// <paramref name="coldRunMs"/>, and never less than the first test. The order is kept: the likeliest killers
    /// stay in, and among tests that have killed nothing the fastest come first, so the front is the most tests the
    /// budget buys.</summary>
    public static string[] Within(string[] ranked, IReadOnlyDictionary<string, double> caseMs, int coldRunMs)
    {
        var budget = SetShare * coldRunMs;
        var spent = 0.0;
        var n = 0;
        while (n < ranked.Length)
        {
            spent += caseMs.GetValueOrDefault(ranked[n]);
            if (n > 0 && spent > budget)
            {
                break;
            }
            n++;
        }
        return ranked[..n];
    }

    /// <summary>How long a probe worker may take to start before the probe gives the mutant to its cold run. Not the
    /// cold run's hard kill: a mutant that hangs while the worker starts would then pay that wait twice, once here
    /// and once in the cold run, and hold a probe slot throughout.</summary>
    public static int ReadyTimeoutMs(double firstReadyMs, int hardKillMs) =>
        (int)Math.Min(hardKillMs, Math.Max(ReadyFloorMs, ReadyPerFirstStart * firstReadyMs));
}
