namespace Engine.Tests;

/// <summary>
/// #858: tests that call their own database or container run several times slower while other lanes run theirs, and
/// the worker's watchdog hard-kills runs that would have passed: memorizer's eight lanes hard-killed 26 of 43 mutants,
/// 11 of them falsely, where one lane hard-killed none. The fixture's tests take 1 s alone and 6 s beside another lane,
/// past the 4x their baseline a warm run allows, on xUnit v2 through VSTest as the corpus runs. With two lanes, every
/// run of the sweep is hard-killed; a hard kill beside other lanes is no verdict, so each is read again alone.
/// </summary>
public class LaneContentionTests
{
    [Test]
    public async Task A_hard_kill_beside_other_lanes_is_re_scored_alone()
    {
        var fx = Harness.CopyFixture("LaneContention", "lane-contention-fixture");
        var report = Path.Combine(Harness.ScratchDir("lane-contention"), "report.json");
        var r = Harness.MutateIn(fx, new Dictionary<string, string>
        {
            ["LANE_CONTENTION_DIR"] = Path.Combine(Harness.ScratchDir("lane-contention-busy"), "busy"),
        },
        [
            "--project", Path.Combine(fx, "LaneContention", "LaneContention.csproj"),
            "--test-project", Path.Combine(fx, "LaneContention.Tests", "LaneContention.Tests.csproj"),
            "--json", report,
            "--workers", "2",
        ]);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        var rows = Harness.ParseReport(report);
        // Add's mutants fail the sum alone; Describe's change an answer no test reads, and survive alone.
        var add = rows.Where(m => m.Line == 8).ToList();
        await Assert.That(add.Count > 0 && add.All(m => m.Status == "Killed")).IsTrue()
            .Because(Harness.RenderRows(rows) + r.Merged);
        var describe = rows.Where(m => m.Line == 11).ToList();
        await Assert.That(describe.Count > 0 && describe.All(m => m.Status == "Survived")).IsTrue()
            .Because(Harness.RenderRows(rows) + r.Merged);
        // No verdict here came from a hard kill, and the summary says which were read again.
        await Assert.That(r.StdOut).DoesNotContain("by timeout").Because(r.Merged);
        await Assert.That(r.StdOut).Contains("timeout kill(s) re-scored alone").Because(r.Merged);
    }
}
