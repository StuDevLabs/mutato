using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Engine.Tests;

/// <summary>
/// How a cold one-shot ENDS. It replays the whole suite in a fresh process, so anything in that
/// suite which never returns is time the whole run pays — and on Polly it paid the full hard-kill
/// backstop, twice, for mutants whose verdict had been decided in the first 200ms.
///
/// Two guards, because one mutant class needs each:
///   * a cold run with a failing test EXITS at that failure — the baseline is verified green, so a
///     failure is a kill and there is nothing further to learn;
///   * a cold run with no failure that goes SILENT exits on the stall window.
/// Both exit rather than cancel, because the hang they exist for parks a thread where cancellation
/// cannot reach it (see HangTests in the fixture).
///
/// Revert check: routing the cold phase back to a bare `dotnet exec tests.dll` leaves mutato outside
/// the loop with neither guard, and both mutants below run to the hard kill instead.
/// </summary>
[NotInParallel] // timing: asserts cold-phase wall + stall windows — runs exclusively
public class ColdBailTests
{
    [Test]
    public async Task Cold_one_shot_exits_at_the_first_failure_and_at_silence()
    {
        Harness.CleanFixture("ColdBail");
        var fx = Harness.Fixture("ColdBail");
        var scratch = Harness.ScratchDir("cold-bail");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("ColdBail",
            "--project", Path.Combine(fx, "ColdBail", "ColdBail.csproj"),
            "--tests-project", Path.Combine(fx, "ColdBail.Tests", "ColdBail.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato hung:\n" + r.Merged);
        // The cold-only wait must not touch the unmutated runs, or this fixture would be measuring a
        // broken baseline rather than the cold guards.
        await Assert.That(r.StdOut).Contains("baseline green");

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) => rows.Single(m => m.Replacement == replacement).Status;

        // Config.Threshold: pinned by ConfigTests, which fails as soon as the suite starts.
        await Assert.That(StatusOf("10 - 5")).IsEqualTo("Killed");
        // Untouched.Seed: nothing asserts it, so its cold run never fails. It goes quiet with the
        // hanging test still in flight and the stall window ends it — Killed on an inferred verdict,
        // which is the conservative call because a run that never finished is not a survivor.
        await Assert.That(StatusOf("2 - 3")).IsEqualTo("Killed");

        // Piggybacked (#467): the JSON traces each kill. The failing cold run names the test that
        // killed it (its message names the test class), and the stall names its window, not a test.
        var json = Harness.ReportMutantNodes(report);
        var failed = json.Single(m => m["replacement"]!.GetValue<string>() == "10 - 5");
        await Assert.That(failed["killedBy"]?.AsArray().Count).IsEqualTo(1).Because(failed.ToJsonString());
        await Assert.That(failed["statusReason"]!.GetValue<string>()).StartsWith("cold one-shot (");
        await Assert.That(failed["statusReason"]!.GetValue<string>()).Contains("ConfigTests");
        var stalled = json.Single(m => m["replacement"]!.GetValue<string>() == "2 - 3");
        await Assert.That(stalled["killedBy"]).IsNull();
        await Assert.That(stalled["statusReason"]!.GetValue<string>()).Contains("stall window");

        // The stall is REPORTED, not silently folded into the kill count: "it hung" and "a test
        // failed" are different facts and a tail that cannot tell them apart is what made the Polly
        // one unreadable.
        await Assert.That(r.StdOut).Contains("stalled").Because(
            "the stall guard's verdict should be reported as inferred, not filed under plain kills:\n" + r.Merged);

        // THE regression guard. Both cold runs self-terminate in seconds; without the guards they sit
        // until the cold deadline or the hard-kill backstop after it, and the cold phase blows past the
        // deadline the run printed. Asserted on the reported cold phase rather than total wall so a slow
        // build on a loaded CI box cannot move it.
        var cold = Regex.Match(r.StdOut, @"cold\s+([\d.]+)s");
        await Assert.That(cold.Success).IsTrue().Because("no cold phase row in the report tail:\n" + r.Merged);
        var coldSec = double.Parse(cold.Groups[1].Value);
        var deadline = Regex.Match(r.Merged, @"(\d+)s deadline, \d+s hard kill");
        await Assert.That(deadline.Success).IsTrue().Because("the run did not state its cold deadline:\n" + r.Merged);
        await Assert.That(coldSec < int.Parse(deadline.Groups[1].Value)).IsTrue().Because(
            $"cold phase took {coldSec}s — the one-shots are running to the hard kill instead of exiting "
            + $"at the first failure / at silence:\n" + r.Merged);
    }
}
