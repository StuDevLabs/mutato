using System.Globalization;
using System.Text.RegularExpressions;

namespace Engine.Tests;

/// <summary>
/// The cold phase's timeouts are derived from ONE measurement, and this fixture pins WHICH. Its suite
/// takes ~1s of wall but ~12s of summed test time (12 one-second tests across 12 collections, run in
/// parallel), so the two candidate sizings are far apart: a 30s deadline / 40s hard kill off the wall,
/// versus 63s / 120s off the sum.
/// <para>
/// mutato used the sum. On a real target the factor is the parallelism of the suite — Polly measures
/// 4.3s of wall against 24s+ of summed test time — which pinned every cold mutant at the 110s cap
/// with a flat 120s hard kill. The last two mutants of a 381-mutant run then each sat for two silent
/// minutes on a suite that runs in four seconds, and the run was reported as hung.
/// </para>
/// </summary>
public class ColdBudgetTests
{
    [Test]
    public async Task Cold_budgets_are_sized_off_suite_wall_not_the_sum_of_test_times()
    {
        Harness.CleanFixture("ColdBudget");
        var fx = Harness.Fixture("ColdBudget");

        var r = Harness.Mutate("ColdBudget",
            "--project", Path.Combine(fx, "ColdBudget", "ColdBudget.csproj"),
            "--tests-project", Path.Combine(fx, "ColdBudget.Tests", "ColdBudget.Tests.csproj"));

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green");
        // Both mutants die -> exit 0. A budget so tight it false-timed-out a legitimate run would
        // show up here as well as in the numbers below.
        await Assert.That(r.ExitCode == 0).IsTrue().Because($"expected exit 0 (all killed), got {r.ExitCode}:\n" + r.Merged);

        // "  1 cold full-suite run(s), 11 at a time: ~2.6s each · 30s deadline, 40s hard kill"
        var m = Regex.Match(r.Merged,
            @"cold full-suite run\(s\).*?~(?<est>[\d.]+)s each · (?<deadline>\d+)s deadline, (?<kill>\d+)s hard kill");
        await Assert.That(m.Success).IsTrue().Because(
            "the run did not state what its cold phase would cost — that line is the only warning a user gets "
            + "before the sweep goes quiet:\n" + r.Merged);

        var est = double.Parse(m.Groups["est"].Value, CultureInfo.InvariantCulture);
        var deadline = int.Parse(m.Groups["deadline"].Value, CultureInfo.InvariantCulture);
        var hardKill = int.Parse(m.Groups["kill"].Value, CultureInfo.InvariantCulture);

        // ~1s of wall (+ process-start slack) against ~12s summed. Generous upper bound: the point is
        // that the estimate cannot be the sum, not that a loaded CI box hits a particular tenth.
        await Assert.That(est).IsLessThan(6.0).Because(
            $"the per-run estimate ({est}s) looks like the SUM of this fixture's test times (~12s), not the "
            + "wall of one parallel run (~1s)");
        await Assert.That(deadline).IsEqualTo(30).Because(
            $"expected the 30s floor off a ~1s suite; {deadline}s is what sizing off the ~12s sum produces:\n" + r.Merged);
        // The hard kill trails the deadline instead of being a flat constant, so the worst case stays
        // proportional to the suite: 120s here would mean a hung cold mutant holds a 1-second suite
        // open for two minutes.
        await Assert.That(hardKill).IsEqualTo(40).Because(r.Merged);

        // …and the tail must keep talking while it waits. The fixture's cold one-shot runs for 12s
        // against a 5s heartbeat, so beats have to land AFTER the warm lanes have drained — the
        // window that used to go completely silent, which is what made a working run look hung.
        var beat = Regex.Match(r.Merged,
            @"… cold (?<done>\d+)/(?<total>\d+) done, (?<running>\d+) running: (?<where>.+?) \((?<elapsed>\d+)s/(?<budget>\d+)s\)");
        await Assert.That(beat.Success).IsTrue().Because(
            "no cold-phase heartbeat: once the warm lanes drain the run said nothing at all while the cold "
            + "subprocesses ran, which is indistinguishable from a hang:\n" + r.Merged);
        await Assert.That(beat.Groups["running"].Value).IsEqualTo("1");
        // Names the mutant's source position, not just a count — "1 running" for a minute does not
        // tell you what it is running.
        await Assert.That(beat.Groups["where"].Value).Contains(".cs:");
        // Clocked against the wall it will actually be killed at, so the wait has a visible end.
        await Assert.That(beat.Groups["budget"].Value).IsEqualTo("40");
    }
}
