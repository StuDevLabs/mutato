using Mutato.Cli.Coverage;
using Mutato.Cli.Presentation;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Sweep;

/// <summary>
/// The suite as a sweep of its mutants sees it: where its tests run, what the coverage pass measured of them, and where
/// verdicts go. The scoring sweep and every pass after it work on the same one; a pass that must not touch the run's
/// verdicts, or that leaves tests out, works on a copy with that changed.
/// </summary>
/// <param name="Coverage">Which tests cover which mutant, and what each test cost.</param>
/// <param name="TimeoutSec"><c>--timeout</c>, the ceiling of a mutant's budget.</param>
/// <param name="WallMs">What one unmutated run of the whole suite took.</param>
/// <param name="Abort">The run is being stopped.</param>
internal sealed record SweptSuite(
    IWorkerPool Pool,
    RunUi Ui,
    CoverageData Coverage,
    int TimeoutSec,
    double WallMs,
    VerdictLedger Ledger,
    CancellationToken Abort)
{
    /// <summary>The run's clock.</summary>
    public TimeProvider Time => Pool.Time;
}
