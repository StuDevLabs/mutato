using Mutato.Cli.Coverage;
using Mutato.Cli.History;
using Mutato.Cli.Model;
using Mutato.Cli.Setup;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Sweep;

/// <summary>
/// One suite of a run as its phases leave it (ADR 0002): the <see cref="Setup.Suite"/> its build settled, its view
/// of the history, its coverage pass and routing, then its sweep. Each phase is its own module's; this only holds
/// what they hand each other.
/// </summary>
internal sealed class SuiteRun : IDisposable
{
    public SuiteRun(Suite suite)
    {
        Suite = suite;
        History = new SuiteHistory(suite);
        Coverage = new SuiteCoverage(suite, History);
    }

    public Suite Suite
    {
        get;
    }
    public SuiteHistory History
    {
        get;
    }
    public SuiteCoverage Coverage
    {
        get;
    }
    /// <summary>Its sweep, once it started; null for a suite an aborted run stopped before.</summary>
    public SuiteSweep? Sweep
    {
        get; private set;
    }
    /// <summary>The coverage pass and routing, in wall time, for the summary's line per suite.</summary>
    public TimeSpan CoverWall
    {
        get; set;
    }

    public string Name => Suite.Name;

    public SuiteSweep StartSweep() => Sweep = new SuiteSweep(Suite, History, Coverage);

    /// <summary>The suite's verdicts, frozen (<see cref="SuiteSweep.Outcome"/>).</summary>
    public RunOutcome Outcome(IReadOnlyList<Mutant> catalog) =>
        Sweep?.Outcome(catalog) ?? Suite.Ledger.Snapshot(catalog, new HashSet<int>());

    /// <summary>Its say on the run's verdicts (<see cref="SuiteVerdicts.MergeRun"/>).</summary>
    public SuiteTally Tally() => new(Name, Suite.Reaches, Suite.Considers, Suite.Ledger,
        () => Sweep?.LeftWarm() ?? []);

    public void Dispose()
    {
        Coverage.CancelPendingRecheck();
        Suite.Dispose();
    }
}
