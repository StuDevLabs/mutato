using Mutato.Cli.Model;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Sweep;

/// <summary>The warm sweep's mechanics, frozen once the sweep completes: the report reads this record, never the live
/// scheduler.</summary>
internal sealed record SweepStats(
    WarmRunStats Runs, IReadOnlyList<(Mutant M, int Ceiling)> HardKills, IReadOnlyDictionary<int, int> BudgetOf,
    AloneRescoreTally Alone = default, UnstableTally? UnstableTests = null,
    IReadOnlyList<string>? ChangedSnapshots = null)
{
    public UnstableTally Unstable => UnstableTests ?? UnstableTally.None;

    /// <summary>Two suites' sweeps as the run's (ADR 0002): counts add, the widest sweep's lanes stand.</summary>
    public static SweepStats Plus(SweepStats a, SweepStats b) => new(
        a.Runs.Plus(b.Runs),
        [.. a.HardKills, .. b.HardKills],
        a.BudgetOf.Concat(b.BudgetOf.Where(kv => !a.BudgetOf.ContainsKey(kv.Key)))
            .ToDictionary(kv => kv.Key, kv => kv.Value),
        a.Alone.Plus(b.Alone),
        a.Unstable.Plus(b.Unstable),
        [.. a.ChangedSnapshots ?? [], .. b.ChangedSnapshots ?? []]);
}
