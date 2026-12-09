using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// A cold run's ending as a verdict: a clean exit survives, anything else kills, an abort leaves it unanswered, and a
/// hang keeps the limit it ran into.
/// </summary>
public class ColdDecisionTests
{
    private static readonly ColdBudget Budget = new(EstimatedRunMs: 2_000, DeadlineMs: 10_000, HardKillMs: 30_000,
        StallMs: 5_000);

    private static ColdSettlement Settle(int? exit, bool aborted = false, bool viaWorker = true,
        (string, string?)? killer = null) => ColdDecision.Settle(
        new ColdReading(exit, aborted, viaWorker, killer),
        Budget);

    [Test]
    public async Task A_clean_exit_is_a_survivor_even_while_aborting()
    {
        foreach (var aborted in new[] { false, true })
        {
            var s = Settle(0, aborted);
            await Assert.That(s.Status).IsEqualTo(MutantStatus.Survived);
            await Assert.That(s.Evidence).IsEqualTo("the full suite passed");
            await Assert.That(s.Unnamed).IsFalse();
        }
    }

    [Test]
    public async Task An_exit_or_a_hard_kill_while_aborting_is_no_verdict()
    {
        await Assert.That(Settle(ColdVerdict.TestFailed, aborted: true)).IsEqualTo(ColdSettlement.Unanswered);
        await Assert.That(Settle(null, aborted: true)).IsEqualTo(ColdSettlement.Unanswered);
        await Assert.That(ColdSettlement.Unanswered.Reason("cold")).IsNull();
    }

    [Test]
    public async Task A_hard_kill_is_a_hang_at_the_hard_kill_budget_whatever_test_was_named()
    {
        var s = Settle(null, killer: ("T.Kills", "boom"));
        await Assert.That(s.Status).IsEqualTo(MutantStatus.Killed);
        await Assert.That(s.Hang).IsEqualTo(ColdHang.HardKill);
        await Assert.That(s.HangLimitMs(Budget)).IsEqualTo(30_000);
        await Assert.That(s.KilledBy).IsNull();
        await Assert.That(s.Inferred).IsEqualTo("hard-killed at the cold budget");
        await Assert.That(s.Unnamed).IsFalse();
    }

    [Test]
    public async Task Stall_and_deadline_exits_are_hangs_at_their_own_limit()
    {
        var stalled = Settle(ColdVerdict.Stalled, killer: ("T.Kills", null));
        await Assert.That(stalled.Hang).IsEqualTo(ColdHang.Stalled);
        await Assert.That(stalled.HangLimitMs(Budget)).IsEqualTo(5_000);
        await Assert.That(stalled.KilledBy).IsNull();
        await Assert.That(stalled.Reason("static init"))
            .IsEqualTo("static init: stalled — no test completed inside the 5000 ms stall window");

        var late = Settle(ColdVerdict.Incomplete);
        await Assert.That(late.Hang).IsEqualTo(ColdHang.Deadline);
        await Assert.That(late.HangLimitMs(Budget)).IsEqualTo(10_000);
        await Assert.That(late.Inferred).IsEqualTo("ran past the cold deadline");
    }

    [Test]
    public async Task A_kill_names_the_test_the_worker_said_failed()
    {
        var s = Settle(ColdVerdict.TestFailed, killer: ("T.Kills", null));
        await Assert.That(s.KilledBy).IsEqualTo("T.Kills");
        await Assert.That(s.Evidence).IsEqualTo("a test failed");
        await Assert.That(s.Hang).IsEqualTo(ColdHang.None);
        await Assert.That(s.HangLimitMs(Budget)).IsEqualTo(0);
        await Assert.That(s.Unnamed).IsFalse();
        await Assert.That(Settle(ColdVerdict.Crashed, killer: ("T.Kills", "Expected 1")).Evidence)
            .IsEqualTo("Expected 1");
    }

    [Test]
    public async Task An_unnamed_kill_says_what_the_exit_code_means_to_the_runner_that_ran()
    {
        await Assert.That(Settle(ColdVerdict.TestFailed, viaWorker: false).Evidence).IsEqualTo("a test failed");
        await Assert.That(Settle(ColdVerdict.DiscoveryEmpty).Evidence).IsEqualTo("discovery found no tests");
        // A bare exec's runner has its own codes: MTP's 3 is an aborted session.
        var exec = Settle(ColdVerdict.DiscoveryEmpty, viaWorker: false);
        await Assert.That(exec.Evidence).IsEqualTo("the test run exited 3");
        await Assert.That(exec.Unnamed).IsTrue();
    }

    [Test]
    public async Task A_fresh_worker_kill_says_how_its_test_was_chosen()
    {
        var s = ColdDecision.FreshKill("T.Kills", null, "last run's killer");
        await Assert.That(s.Status).IsEqualTo(MutantStatus.Killed);
        await Assert.That(s.KilledBy).IsEqualTo("T.Kills");
        await Assert.That(s.Reason("static init"))
            .IsEqualTo("static init: a test failed (last run's killer, alone in a fresh process)");
    }
}
