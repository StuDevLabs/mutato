namespace Engine.Tests;

/// <summary>
/// #854: a timeout can be another lane's doing. Aspire's CdkBootstrap tests wait up to 10 s on a machine-wide named mutex
/// that a neighbour's mutant never releases, and DedicatedThreadPool's spinning mutants starve every lane's cores. The
/// re-score a cooperative timeout gets (requeued once, to the tail of the sweep) runs beside the same neighbours, so it
/// times out again and the kill stands. The fixture's tests take 50 ms alone and 700 ms while another process runs one;
/// with two lanes, every reading of the sweep times out, the requeued one too. A timeout beside other lanes is no
/// verdict until read again alone.
/// </summary>
public class LaneTimeoutsTests
{
    [Test]
    public async Task A_timeout_beside_other_lanes_is_re_scored_alone()
    {
        var fx = Harness.CopyFixture("LaneTimeouts", "lane-timeouts-fixture");
        var report = Path.Combine(Harness.ScratchDir("lane-timeouts"), "report.json");
        var r = Harness.MutateIn(fx, new Dictionary<string, string>
        {
            ["LANE_TIMEOUTS_DIR"] = Path.Combine(Harness.ScratchDir("lane-timeouts-busy"), "busy"),
        },
        [
            "--project", Path.Combine(fx, "LaneTimeouts", "LaneTimeouts.csproj"),
            "--test-project", Path.Combine(fx, "LaneTimeouts.Tests", "LaneTimeouts.Tests.csproj"),
            "--json", report,
            "--workers", "2",
        ]);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        var rows = Harness.ParseReport(report);
        // Every mutant changes an answer no test reads: alone, each survives.
        await Assert.That(rows.Count > 0 && rows.All(m => m.Status == "Survived")).IsTrue()
            .Because(Harness.RenderRows(rows) + r.Merged);
        // No verdict came from a timeout, and the summary says which were read again.
        await Assert.That(r.StdOut).DoesNotContain("by timeout").Because(r.Merged);
        await Assert.That(r.StdOut).Contains("re-scored alone").Because(r.Merged);
    }
}
