using Mutato.Cli.Presentation;

namespace Cli.Tests;

public class PhaseSummaryTests
{
    private static RunSummary Sample(double coldS, double recheckS) => new(
        Scored: 10, Killed: 8, TimeoutCoop: 0, TimeoutHard: 0, Survived: 2, NoCoverage: 0,
        Score: 80, ThresholdBreak: null, ThresholdHigh: null,
        Workers: 4, Respawns: 0, WarmCovered: 10, MsPerMutant: 20, Cold: 2,
        BuildS: 5, CoverageS: 10, WarmS: 50, ColdS: coldS, TotalS: 5 + 10 + 50 + coldS + recheckS,
        HardUnguarded: 0, HardGuarded: 0, DataKilled: 0, DataDenom: 0,
        AuditS: 0, AuditSampled: 0, AuditDiverged: 0, AuditFlaky: 0,
        SuiteIdempotent: true, FirstTouchFound: 0, FirstTouchRerouted: 0,
        CandidatesCollected: 0, CandidatesKept: 0, CandidateFilesReverted: 0,
        HtmlPath: null,
        RecheckS: recheckS);

    [Test]
    public async Task Summary_renders_rechecks_row_separately_from_overlapped_cold_tail()
    {
        var lines = SummaryRenderer.Render(Sample(coldS: 1.2, recheckS: 25.0), color: false).ToList();
        await Assert.That(
            lines.Any(l => l.Contains("cold") && l.Contains("1.2s") && l.Contains("overlapped"))).IsTrue();
        await Assert.That(lines.Any(l => l.Contains("rechecks") && l.Contains("25.0s"))).IsTrue();
    }

    [Test]
    public async Task Summary_omits_rechecks_row_when_negligible()
    {
        var lines = SummaryRenderer.Render(Sample(coldS: 1.0, recheckS: 0.01), color: false).ToList();
        await Assert.That(lines.Any(l => l.Contains("rechecks"))).IsFalse();
    }
}
