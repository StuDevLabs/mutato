using System.Globalization;
using System.Text.RegularExpressions;

namespace Engine.Tests;

/// <summary>
/// The cold phase's timeouts are derived from ONE measurement, and this fixture pins WHICH. Its suite
/// takes ~1s of wall but ~12s of summed test time (12 one-second tests across 12 collections, run in
/// parallel), so the two candidate sizings are far apart: a 10s deadline / 15s hard kill off the wall,
/// versus 53s / 58s off the sum.
/// <para>
/// mutato used the sum. On a real target the factor is the parallelism of the suite — Polly measures
/// 4.3s of wall against 24s+ of summed test time — which pinned every cold mutant at the 110s cap
/// with a flat 120s hard kill. The last two mutants of a 381-mutant run then each sat for two silent
/// minutes on a suite that runs in four seconds, and the run was reported as hung.
/// </para>
/// </summary>
[NotInParallel] // timing: asserts budgets sized off a ~1s measured wall — load would skew it
public class ColdBudgetTests
{
    [Test]
    public async Task Cold_budgets_are_sized_off_suite_wall_not_the_sum_of_test_times()
    {
        Harness.CleanFixture("ColdBudget");
        var fx = Harness.Fixture("ColdBudget");

        var r = Harness.Mutate("ColdBudget",
            "--project", Path.Combine(fx, "ColdBudget", "ColdBudget.csproj"),
            "--tests-project", Path.Combine(fx, "ColdBudget.Tests", "ColdBudget.Tests.csproj"),
            // A 100% gate turns "any survivor" into exit 2 (#394) — the survivor check below.
            "--threshold-break", "100");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green");
        // Exit 2 = below the 100% break, i.e. a survivor, and there is exactly one by design: Untouched.Seed, whose cold run has
        // no failing test to stop at and so replays the suite to the end. That is what keeps a cold
        // tail long enough to heartbeat now that a KILLED cold mutant exits at its first failure.
        // It doubles as the check that the stall guard did not false-fire: a stall would have scored
        // this survivor Killed and taken the exit code to 0.
        await Assert
            .That(r.ExitCode == 2)
            .IsTrue()
            .Because($"expected exit 2 (one survivor by design), got {r.ExitCode}:\n" + r.Merged);
        await Assert.That(r.Merged).DoesNotContain("stalled").Because(
            "the stall guard fired on a legitimately slow cold run — its window is too tight for a suite "
            + "whose tests land ~1s apart:\n" + r.Merged);

        // "  2 cold full-suite run(s), 11 at a time: ~2.6s each · stops at first failure · 5s stall
        //  guard, 10s deadline, 15s hard kill" — the middle segment lists whichever early exits the
        //  host supports, so it is matched loosely; the numbers either side are the contract.
        var m = Regex.Match(r.Merged,
            @"cold full-suite run\(s\).*?~(?<est>[\d.]+)s each ·.*?(?<deadline>\d+)s deadline, (?<kill>\d+)s hard kill");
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
        // The deadline is 4 × wall + 5 s, floored at 10 s (ColdBudgetTests in Cli.Tests pins the floor and
        // cap branches). The estimate printed above is wall + 1.5 s to a tenth, so recover the wall from it
        // rather than assume it stays under the ~1.25 s where the floor decides: on a loaded box it can
        // land past that, and the deadline then grows with it. Both printed numbers are rounded, hence
        // the range. Off the ~12s sum the deadline would be 53s.
        static int DeadlineSeconds(double wallSec) => (int)(Math.Clamp(4 * wallSec + 5, 10, 110));

        var wall = est - 1.5;
        var (lo, hi) = (DeadlineSeconds(wall - 0.05), DeadlineSeconds(wall + 0.05));
        await Assert.That(deadline >= lo && deadline <= hi).IsTrue().Because(
            $"expected a {lo}–{hi}s deadline off the ~{wall:F1}s wall the estimate implies; {deadline}s is not "
            + "sized off that wall (off the ~12s sum it would be 53s):\n" + r.Merged);
        // The hard kill trails the deadline instead of being a flat constant, so the worst case stays
        // proportional to the suite: 58s here would mean a hung cold mutant holds a 1-second suite
        // open for two minutes.
        await Assert.That(hardKill).IsEqualTo(deadline + 5).Because(r.Merged);

        // …and the tail must keep talking while it waits. The surviving mutant's cold one-shot runs
        // ~6s (6 sequential cold-only tests) against a 5s heartbeat, so a beat has to land AFTER the
        // warm lanes have drained — the window that used to go completely silent, which is what made
        // a working run look hung. `running: 1` is the other cold mutant having already exited at its
        // first failing test, which is the behaviour that made this fixture need a survivor at all.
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
        await Assert.That(beat.Groups["budget"].Value).IsEqualTo(hardKill.ToString(CultureInfo.InvariantCulture));
    }
}
