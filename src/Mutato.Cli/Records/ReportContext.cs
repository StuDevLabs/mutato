using Mutato.Cli.Build;
using Mutato.Cli.Coverage;
using Mutato.Cli.History;
using Mutato.Cli.Model;
using Mutato.Cli.Setup;
using Mutato.Cli.Sweep;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Records;

internal sealed record PhaseTimes(
    TimeSpan Build, TimeSpan Coverage, TimeSpan Warm, TimeSpan Total, TimeSpan Audit,
    TimeSpan Recheck = default);

/// <summary>The presentation-time extras the report tail needs BESIDES the outcome — plan
/// flags, phase timings, sweep mechanics, trust findings. The verdicts themselves are only
/// ever read from the <see cref="RunOutcome"/>.</summary>
internal sealed record ReportContext(
    RunPlan Plan,
    Dictionary<int, string[]> CovMap,
    SweepStats Sweep,
    List<Mutant> WarmCovered,
    int ColdCount,
    string TargetFileName,
    PhaseTimes Times,
    bool Aborted,
    IsolationAudit? Audit,
    FirstTouchScan FirstTouch,
    IReadOnlyList<string> UnansweredRechecks,
    ColdPhaseOutcome Cold,
    InstrumentationRecovery? Recovery = null,
    BindRecurrence Binds = default,
    // The audit sweep's drift-watch counters, kept apart from <see cref="Sweep"/> because the
    // sweep-mechanics rows are about the primary sweep. The trust banner adds the two: it
    // speaks about the run, and <see cref="Binds"/> is already counted pool-wide.
    WarmRecycles AuditRecycles = default,
    // Mutants also hit outside any test, tried warm on their named tests first.
    IReadOnlyList<Mutant>? WarmFirst = null,
    // How many of WarmFirst are there for a hit under a type initializer, not one outside any test.
    int TypeInitFirst = 0,
    // Mutants hit off their test's flow and attributed to the running test, decided warm.
    IReadOnlyList<Mutant>? OffFlow = null,
    // Verdicts taken from the run history without re-running them.
    ReuseSummary? Reuse = null,
    // The target files the tests compile their own copy of, as one sentence.
    string? Linked = null,
    // The coverage pass's seconds when the default recheck skipped itself for them, else 0.
    double RecheckSkippedS = 0,
    // Which target a mutant belongs to, in a run with several (ADR 0002); null for a run's only target.
    Func<Mutant, string>? TargetOf = null,
    // Every suite's first-touch scan, in a run with several (ADR 0002); null for a run's only suite, whose scan is
    // FirstTouch.
    IReadOnlyList<FirstTouchScan>? FirstTouches = null,
    // Each suite's warm sweep for the MUTATE_TIMING dump, in a run with several; null for a run's only suite.
    IReadOnlyList<SuiteTiming>? Timings = null,
    // Every mutant the build made, in scope or not: a detached run's mutant handles are keyed over it.
    IReadOnlyList<Mutant>? KeyCatalog = null,
    // Each test's unmutated duration, from every suite's coverage pass (the first suite's, for a uid two share).
    IReadOnlyDictionary<string, double>? Baselines = null,
    // The tests the reports name, by suite.
    ReportTests? Tests = null,
    // The GitHub Actions job the run is in, which gets the run's section of its summary; null outside Actions.
    GitHubActionsRun? GitHub = null,
    // Every target's file name, in a run with several; null for a run's only target, which is TargetFileName.
    IReadOnlyList<string>? TargetFileNames = null)
{
    /// <summary>Each mutant's covering tests as the reports list them: the "*" of a hit with no test running names
    /// no test.</summary>
    public Dictionary<int, string[]> ReportedCoverage() => CovMap.ToDictionary(kv => kv.Key,
        kv => kv.Value.Where(u => u != CoverageMap.Sentinel
            && !u.EndsWith(": " + CoverageMap.Sentinel, StringComparison.Ordinal)).ToArray());
}

/// <summary>One suite's warm sweep as the timing dump reads it: its own ledger, budgets and covering tests.</summary>
internal sealed record SuiteTiming(string Suite, IReadOnlyList<Mutant> WarmCovered, VerdictLedger Ledger,
    SweepStats Stats, IReadOnlyDictionary<int, string[]> CovMap);
