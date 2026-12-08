using Mutato.Cli.Model;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Sweep;

/// <summary>The warm sweep's mechanics counters, frozen once the sweep completes — the report
/// reads this record, never the live scheduler.</summary>
internal sealed record SweepStats(
    long WarmMs, int TimeoutKilled, int CrashKilled, int Respawns, int Requeued, int UnderRanKilled,
    IReadOnlyList<(Mutant M, int Ceiling)> HardKills, IReadOnlyDictionary<int, int> BudgetOf,
    WarmRecycles Recycles, int ColdConfirmations, int WarmFirstRechecks, int OffFlowRechecks, int LanesMax,
    int RunsAnswered, int SetupHardKills, int TestHardKills, AloneRescoreTally Alone = default)
{
    /// <summary>Every warm run of the sweep was hard-killed with no test running: stuck in the suite's
    /// set-up, not on a mutant, so its kills score nothing. The number of those runs, or 0.</summary>
    public int SystemicHardKills => RunsAnswered == 0 && TestHardKills == 0 ? SetupHardKills : 0;

    /// <summary>Two suites' sweeps as the run's (ADR 0002): counts add, the widest sweep's lanes stand.</summary>
    public static SweepStats Plus(SweepStats a, SweepStats b) => new(
        a.WarmMs + b.WarmMs, a.TimeoutKilled + b.TimeoutKilled, a.CrashKilled + b.CrashKilled,
        a.Respawns + b.Respawns, a.Requeued + b.Requeued, a.UnderRanKilled + b.UnderRanKilled,
        [.. a.HardKills, .. b.HardKills],
        a.BudgetOf.Concat(b.BudgetOf.Where(kv => !a.BudgetOf.ContainsKey(kv.Key)))
            .ToDictionary(kv => kv.Key, kv => kv.Value),
        a.Recycles.Plus(b.Recycles), a.ColdConfirmations + b.ColdConfirmations,
        a.WarmFirstRechecks + b.WarmFirstRechecks, a.OffFlowRechecks + b.OffFlowRechecks,
        Math.Max(a.LanesMax, b.LanesMax), a.RunsAnswered + b.RunsAnswered, a.SetupHardKills + b.SetupHardKills,
        a.TestHardKills + b.TestHardKills, a.Alone.Plus(b.Alone));
}
