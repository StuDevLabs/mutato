using Mutato;
using Mutato.Cli.History;
using Mutato.Cli.Model;

namespace Mutato.Cli.Verdicts;

/// <summary>
/// The run's verdict on a mutant from the verdicts of its suites (ADR 0002). Each suite scores into its own ledger, and
/// the run's verdict is a pure merge of them, never a ledger they share: a later suite's coverage pass marks what it
/// doesn't cover NoCoverage, which in a shared ledger would write over an earlier suite's survivor.
/// </summary>
internal static class SuiteVerdicts
{
    /// <summary>
    /// <see cref="MutantStatus.Killed"/> if any suite killed it (a timeout is a kill, as the score counts it), else
    /// Pending if any suite left it unanswered, else Survived if any suite ran it, else NoCoverage. Pending beats
    /// Survived: a survivor in one suite with no answer from another is not a proven survivor. <paramref name="said"/>
    /// is each suite's verdict, in the run's order, for the suites that had a say (a suite that never ran the mutant,
    /// because an earlier one killed it, has none); with none, the mutant is Pending. With <paramref name="named"/>,
    /// the test that killed it is named with its suite (<see cref="Named"/>), since two test assemblies can share a test
    /// id.
    /// </summary>
    public static Verdict Merge(IReadOnlyList<(string Suite, Verdict Verdict)> said, bool named)
    {
        foreach (var (suite, v) in said)
        {
            if (IsKill(v.Status))
            {
                return named && v.KilledBy is { } test ? v with { KilledBy = Named(suite, test) } : v;
            }
        }

        foreach (var status in (ReadOnlySpan<MutantStatus>)[MutantStatus.Pending, MutantStatus.Survived])
        {
            foreach (var (_, v) in said)
            {
                if (v.Status == status)
                {
                    return v;
                }
            }
        }

        foreach (var (_, v) in said)
        {
            if (v.Status != MutantStatus.NoCoverage)
            {
                return v;
            }
        }
        return said.Count > 0 ? said[0].Verdict : default;
    }

    /// <summary>Whether a suite's verdict ends the mutant's run: a later suite doesn't run a mutant an earlier one
    /// killed.</summary>
    /// <summary>The run's first-touch-left-warm mutants from each suite's: a mutant some suite left in a warm lane,
    /// unless another suite that saw it survive decided it outside a warm lane. A cold read that verified the survival
    /// verifies the run's survivor. That override is for survivors only: a suite that left the mutant warm and killed it
    /// there (a warm kill, which decides the run's verdict) keeps it marked. Any other warm reading (no coverage, never
    /// scored) doesn't undo a verified survival. Each suite gives the mutants it left warm, those it recorded Survived
    /// and those it killed (<see cref="IsKill"/>).</summary>
    public static HashSet<int> LeftWarm(
        IReadOnlyList<(IReadOnlySet<int> LeftWarm, IReadOnlySet<int> Survived, IReadOnlySet<int> Killed)> suites)
    {
        var verified = suites.SelectMany(s => s.Survived.Where(id => !s.LeftWarm.Contains(id))).ToHashSet();
        var warmKills = suites.SelectMany(s => s.LeftWarm.Where(s.Killed.Contains)).ToHashSet();
        return suites.SelectMany(s => s.LeftWarm)
            .Where(id => !verified.Contains(id) || warmKills.Contains(id))
            .ToHashSet();
    }

    public static bool IsKill(MutantStatus status) => status is MutantStatus.Killed or MutantStatus.Timeout;

    /// <summary>A test as a run with several suites names it in its reports: prefixed by its suite.</summary>
    public static string Named(string suite, string test) => $"{suite}: {test}";

    /// <summary>The names a run gives its suites: each test project's name, or its path within the checkout where two
    /// share a name.</summary>
    public static IReadOnlyList<string> Names(IReadOnlyList<string> testsProjects)
    {
        var names = testsProjects.Select(p => Path.GetFileNameWithoutExtension(p)).ToList();
        return names.Select((n, i) => names.Count(o => string.Equals(o, n, StringComparison.OrdinalIgnoreCase)) > 1
            ? HistoryStore.SuiteId(testsProjects[i])
            : n).ToList();
    }
}
