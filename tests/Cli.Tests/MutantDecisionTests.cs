using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// How a warm lane's answered reading is settled: sent on to a cold run, left unscored, held for the alone pass, or
/// scored, and which counters and requeues follow from it.
/// </summary>
public class MutantDecisionTests
{
    private static WarmReading Reading(RunResult r, SweepKind kind = SweepKind.Scoring, bool warmFirst = false,
        FreshReads fresh = default, bool cleanReplayToCold = false, bool progress = true, bool started = true,
        bool requeuedBefore = false, bool heldBefore = false, bool contended = true, int tests = 2) =>
        new(r, tests, kind, warmFirst, fresh, cleanReplayToCold, progress, started, requeuedBefore, heldBefore,
            contended, "warm lane", BudgetMs: 2_000, ElapsedMs: 1_234, TimeoutOverrun: 7);

    private static Settlement Settle(WarmReading w, bool spun = false) => MutantDecision.Settle(w, () => spun);

    private static readonly RunResult Passed = new(1, 2, 0, Cancelled: false);
    private static readonly RunResult Failed = new(1, 1, 1, Cancelled: false, KilledBy: "T.Kills");
    private static readonly RunResult TimedOut = new(1, 0, 0, Cancelled: true);

    [Test]
    public async Task A_warm_first_survivor_waits_for_the_cold_run()
    {
        var s = Settle(Reading(Passed, warmFirst: true));

        await Assert.That(s.Kind).IsEqualTo(Settled.ToCold);
        await Assert.That(s.Cold).IsEqualTo(ColdReason.WarmFirst);
        await Assert.That(s.ColdVerdict).IsFalse();
        await Assert.That(s.Verdict.Status).IsEqualTo(MutantStatus.Pending);
        // A warm-first kill is a verdict like any other.
        await Assert.That(Settle(Reading(Failed, warmFirst: true)).Kind).IsEqualTo(Settled.Scored);
    }

    [Test]
    public async Task A_fresh_read_that_vouched_for_nothing_goes_cold_as_a_cold_verdict()
    {
        var s = Settle(Reading(TimedOut, fresh: new FreshReads(ToCold: true)));

        await Assert.That(s.Kind).IsEqualTo(Settled.ToCold);
        await Assert.That(s.Cold).IsEqualTo(ColdReason.KillRecheck);
        await Assert.That(s.ColdVerdict).IsTrue();
        await Assert.That(s.Trace).IsEqualTo("kill-recheck-control");
        // Its timeout is the cold run's to count, and never requeued to race it.
        await Assert.That(s.CountsTimeout).IsFalse();
        await Assert.That(s.Requeue).IsFalse();
    }

    [Test]
    public async Task Which_fresh_read_sent_it_cold_picks_the_counter()
    {
        await Assert.That(new FreshReads(true, UnreachedFirst: true, UnreachedNever: true).Cold)
            .IsEqualTo(ColdReason.UnreachedFirstFresh);
        await Assert.That(new FreshReads(true, UnreachedNever: true, Unreached: true).Cold)
            .IsEqualTo(ColdReason.UnreachedFreshNever);
        await Assert.That(new FreshReads(true, FirstTouch: true, Unreached: true).Cold)
            .IsEqualTo(ColdReason.FirstTouchRead);
        await Assert.That(new FreshReads(true, Unreached: true).Cold).IsEqualTo(ColdReason.Unreached);
        await Assert.That(Settle(Reading(Passed, fresh: new FreshReads(true, UnreachedNever: true))).Trace)
            .IsEqualTo("unreached-fresh-never");
    }

    [Test]
    public async Task A_kill_its_clean_replay_failed_again_goes_cold()
    {
        var s = Settle(Reading(Failed, cleanReplayToCold: true));

        await Assert.That(s.Kind).IsEqualTo(Settled.ToCold);
        await Assert.That(s.Cold).IsEqualTo(ColdReason.CleanReplay);
        await Assert.That(s.ColdVerdict).IsTrue();
    }

    [Test]
    public async Task Alone_an_answer_with_no_test_of_its_own_is_unscored()
    {
        var s = Settle(Reading(TimedOut, SweepKind.AloneRescore, started: false));

        await Assert.That(s.Kind).IsEqualTo(Settled.NoTestTwice);
        await Assert.That(s.Verdict.Status).IsEqualTo(MutantStatus.Pending);
        await Assert.That(s.Verdict.Reason).Contains("no test of its own ran");
        // Not hung again, nor a timeout.
        await Assert.That(s.Hung).IsFalse();
        await Assert.That(s.CountsTimeout).IsFalse();
    }

    [Test]
    public async Task Covering_tests_that_under_ran_are_a_conservative_kill()
    {
        var s = Settle(Reading(new RunResult(1, 1, 0, Cancelled: false), tests: 3));

        await Assert.That(s.Kind).IsEqualTo(Settled.UnderRan);
        await Assert.That(s.Verdict.Status).IsEqualTo(MutantStatus.Killed);
        await Assert.That(s.Verdict.InferredReason).IsEqualTo("covering tests under-ran");
        await Assert.That(s.Verdict.Reason).Contains("1 of 3 ran");
    }

    [Test]
    public async Task A_second_timeout_beside_other_lanes_is_held_for_the_alone_pass()
    {
        var s = Settle(Reading(TimedOut, requeuedBefore: true));

        await Assert.That(s.Kind).IsEqualTo(Settled.Held);
        await Assert.That(s.Verdict.Status).IsEqualTo(MutantStatus.Pending);
        await Assert.That(s.HeldKill.Status).IsEqualTo(MutantStatus.Killed);
        await Assert.That(s.HeldKill.InferredReason).IsEqualTo("cooperative timeout");
        await Assert.That(s.HeldKill.Overrun).IsEqualTo(7);
        await Assert.That(s.Margin).IsEqualTo(7);
        // Counted when the alone pass reads it, and never requeued.
        await Assert.That(s.CountsTimeout).IsFalse();
        await Assert.That(s.Requeue).IsFalse();
    }

    [Test]
    public async Task A_deadline_guard_kill_beside_other_lanes_is_held_at_once()
    {
        var guard = new RunResult(1, 0, 1, Cancelled: false, KilledBy: "T.Waits", GuardKill: true);
        var s = Settle(Reading(guard));

        await Assert.That(s.Kind).IsEqualTo(Settled.Held);
        await Assert.That(s.HeldKill.DeadlineEnded).IsTrue();
        await Assert.That(s.HeldKill.KilledBy).IsEqualTo("T.Waits");
        await Assert.That(s.HeldKill.Overrun).IsEqualTo(0);
        await Assert.That(s.Margin).IsEqualTo(7);
        // Counted when the alone pass reads it, not while held.
        await Assert.That(s.CountsGuardKill).IsFalse();
        // On one lane it is a verdict, a deadline-ended kill.
        var one = Settle(Reading(guard, contended: false));
        await Assert.That(one.Kind).IsEqualTo(Settled.Scored);
        await Assert.That(one.Verdict.DeadlineEnded).IsTrue();
    }

    [Test]
    public async Task A_scored_deadline_kill_is_counted_as_a_guard_kill_not_a_timeout()
    {
        var guard = new RunResult(1, 0, 1, Cancelled: false, KilledBy: "T.Waits", GuardKill: true);

        var one = Settle(Reading(guard, contended: false));
        await Assert.That(one.CountsGuardKill).IsTrue();
        await Assert.That(one.CountsTimeout).IsFalse();
        // Never requeued: it changes counts only.
        await Assert.That(one.Requeue).IsFalse();
        // Read alone, it is counted as it scores.
        await Assert.That(Settle(Reading(guard, SweepKind.AloneRescore)).CountsGuardKill).IsTrue();
        // A failure naming the mutation timeout is one too.
        var named = Failed with { Detail = $"Mutato.{nameof(MutationTimeoutException)}: stopped" };
        await Assert.That(Settle(Reading(named, contended: false)).CountsGuardKill).IsTrue();
        // Not an ordinary kill, a timeout, or a deadline kill sent on to a cold run.
        await Assert.That(Settle(Reading(Failed)).CountsGuardKill).IsFalse();
        await Assert.That(Settle(Reading(TimedOut)).CountsGuardKill).IsFalse();
        await Assert.That(Settle(Reading(guard, fresh: new FreshReads(ToCold: true))).CountsGuardKill).IsFalse();
    }

    [Test]
    public async Task A_neighbours_spin_holds_even_a_first_timeout()
    {
        await Assert.That(Settle(Reading(TimedOut), spun: true) is { Kind: Settled.Held, Spun: true }).IsTrue();
        await Assert.That(Settle(Reading(TimedOut), spun: false).Kind).IsEqualTo(Settled.Scored);
    }

    [Test]
    public async Task The_spin_is_asked_only_of_a_timeout_that_could_be_held()
    {
        var asked = 0;
        MutantDecision.Settle(Reading(Failed), () => ++asked > 0);
        MutantDecision.Settle(Reading(TimedOut, SweepKind.Audit), () => ++asked > 0);
        await Assert.That(asked).IsEqualTo(0);

        MutantDecision.Settle(Reading(TimedOut), () => ++asked > 0);
        await Assert.That(asked).IsEqualTo(1);
    }

    [Test]
    public async Task A_first_timeout_is_scored_killed_and_requeued_once()
    {
        var s = Settle(Reading(TimedOut));

        await Assert.That(s.Kind).IsEqualTo(Settled.Scored);
        await Assert.That(s.Verdict.Status).IsEqualTo(MutantStatus.Killed);
        await Assert.That(s.Verdict.InferredReason).IsEqualTo("cooperative timeout");
        await Assert.That(s.Verdict.Overrun).IsEqualTo(7);
        await Assert.That(s.Trace).IsEqualTo("coop-timeout");
        await Assert.That(s.CountsTimeout).IsTrue();
        await Assert.That(s.Requeue).IsTrue();
        // Alone there is nothing to move past, and it hung again.
        var alone = Settle(Reading(TimedOut, SweepKind.AloneRescore));
        await Assert.That(alone.Requeue).IsFalse();
        await Assert.That(alone.Hung).IsTrue();
        // Nor is one already held requeued.
        await Assert.That(Settle(Reading(TimedOut, SweepKind.Audit, heldBefore: true)).Requeue).IsFalse();
    }

    [Test]
    public async Task A_completed_run_is_scored_from_its_tests()
    {
        var kill = Settle(Reading(Failed));
        await Assert.That(kill.Verdict.Status).IsEqualTo(MutantStatus.Killed);
        await Assert.That(kill.Verdict.KilledBy).IsEqualTo("T.Kills");
        await Assert.That(kill.Verdict.Inferred).IsFalse();
        await Assert.That(kill.Verdict.DeadlineEnded).IsFalse();
        await Assert.That(kill.Verdict.Millis).IsEqualTo(1_234);
        await Assert.That(kill.Trace).IsEqualTo("res");

        var survived = Settle(Reading(Passed));
        await Assert.That(survived.Verdict.Status).IsEqualTo(MutantStatus.Survived);
        await Assert.That(survived.CountsTimeout || survived.Requeue).IsFalse();
    }

    [Test]
    public async Task A_kill_naming_a_snapshot_goes_to_the_snapshot_recheck_from_side_by_side_sweeps()
    {
        var snap = Failed with { Collision = "a.verified.txt" };

        await Assert.That(Settle(Reading(snap)).CollisionKill).IsTrue();
        await Assert.That(Settle(Reading(snap, SweepKind.SharedFailureRecheck)).CollisionKill).IsTrue();
        await Assert.That(Settle(Reading(snap, SweepKind.CollisionRecheck)).CollisionKill).IsFalse();
        await Assert.That(Settle(Reading(Failed)).CollisionKill).IsFalse();
    }

    [Test]
    public async Task A_failure_naming_the_mutation_timeout_is_a_deadline_kill()
    {
        var named = new RunResult(1, 0, 1, Cancelled: false, Detail: $"{nameof(MutationTimeoutException)}: waited");

        await Assert.That(MutantDecision.IsDeadlineKill(named)).IsTrue();
        await Assert.That(MutantDecision.IsDeadlineKill(Failed)).IsFalse();
        await Assert.That(Settle(Reading(named, contended: false)).Verdict.DeadlineEnded).IsTrue();
    }

    private static UnansweredReading Silent(SweepKind kind = SweepKind.Scoring, bool warmFirst = false,
        FreshReads fresh = default, bool progress = true, bool started = true, bool contended = true) =>
        new(kind, warmFirst, fresh, progress, started, contended, "warm lane", ElapsedMs: 4_321);

    private static Settlement Unanswered(UnansweredReading w, int? exitCode, bool spun = false) =>
        MutantDecision.SettleUnanswered(w, () => new HardKill(exitCode, "the worker crashed", Overrun: 9, Margin: 3),
            () => spun);

    private const int Segv = 128 + 11;

    [Test]
    public async Task An_unanswered_fresh_read_goes_cold_without_waiting_on_the_worker()
    {
        var measured = 0;
        var s = MutantDecision.SettleUnanswered(Silent(fresh: new FreshReads(true, FirstTouch: true)),
            () => new HardKill(null, "", 0, measured++), () => true);

        await Assert.That(s.Kind).IsEqualTo(Settled.ToCold);
        await Assert.That(s.Cold).IsEqualTo(ColdReason.FirstTouchRead);
        await Assert.That(s.ColdVerdict).IsTrue();
        await Assert.That(s.Trace).IsEqualTo("kill-recheck-unvouched");
        await Assert.That(measured).IsEqualTo(0);
        // An unanswered read counts only as the read it was, not as an unreached point that never ran.
        await Assert.That(Unanswered(Silent(fresh: new FreshReads(true, UnreachedFirst: true)), null).Cold)
            .IsEqualTo(ColdReason.KillRecheck);
    }

    [Test]
    public async Task A_hard_kill_beside_other_lanes_is_held_with_the_kill_it_would_score()
    {
        var s = Unanswered(Silent(), exitCode: null);

        await Assert.That(s.Kind).IsEqualTo(Settled.Held);
        await Assert.That(s.Verdict.Status).IsEqualTo(MutantStatus.Pending);
        await Assert.That(s.HeldKill.Status).IsEqualTo(MutantStatus.Killed);
        await Assert.That(s.HeldKill.InferredReason).IsEqualTo("hard-killed past its budget");
        await Assert.That(s.HeldKill.Reason)
            .IsEqualTo("warm lane: hard-killed — the worker returned no verdict: the worker crashed");
        await Assert.That(s.HeldKill.Overrun).IsEqualTo(9);
        await Assert.That(s.Margin).IsEqualTo(3);
        await Assert.That(s.NoTest).IsFalse();
        await Assert.That(Unanswered(Silent(started: false, contended: false), null).NoTest).IsTrue();
    }

    [Test]
    public async Task A_crash_of_its_own_is_a_hard_kill_unless_a_neighbour_spun()
    {
        var s = Unanswered(Silent(), Segv);
        await Assert.That(s.Kind).IsEqualTo(Settled.HardKilled);
        await Assert.That(s.Verdict.Status).IsEqualTo(MutantStatus.Killed);
        await Assert.That(s.Verdict.Overrun).IsEqualTo(9);
        await Assert.That(s.Hung).IsFalse();

        await Assert.That(Unanswered(Silent(), Segv, spun: true) is { Kind: Settled.Held, Spun: true }).IsTrue();
    }

    [Test]
    public async Task Only_the_scoring_sweep_holds_a_hard_kill()
    {
        await Assert.That(Unanswered(Silent(warmFirst: true), null).Kind).IsEqualTo(Settled.HardKilled);
        await Assert.That(Unanswered(Silent(SweepKind.Audit), null).Kind).IsEqualTo(Settled.HardKilled);
        await Assert.That(Unanswered(Silent(contended: false), null).Kind).IsEqualTo(Settled.HardKilled);
    }

    [Test]
    public async Task Alone_a_hard_kill_before_any_test_is_unscored_and_a_hang_or_crash_confirms()
    {
        var noTest = Unanswered(Silent(SweepKind.AloneRescore, started: false), null);
        await Assert.That(noTest.Kind).IsEqualTo(Settled.NoTestTwice);
        await Assert.That(noTest.Verdict.Status).IsEqualTo(MutantStatus.Pending);
        await Assert.That(noTest.Verdict.Reason).Contains("hard-killed before any of its tests started");

        var hung = Unanswered(Silent(SweepKind.AloneRescore), WorkerExit.Overstay);
        await Assert.That(hung is { Kind: Settled.HardKilled, Hung: true }).IsTrue();
        var crashed = Unanswered(Silent(SweepKind.AloneRescore, started: false), Segv);
        await Assert.That(crashed is { Kind: Settled.HardKilled, Hung: false }).IsTrue();
    }
}
