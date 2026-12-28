using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Which rechecks a warm reading gets: a kill's fresh-worker re-read, then a survivor's fresh read.
/// </summary>
public class RecheckPlanTests
{
    private static readonly RunResult Passed = new(1, 2, 0, Cancelled: false);
    private static readonly RunResult Failed = new(1, 1, 1, Cancelled: false, KilledBy: "T.Kills");
    private static readonly RunResult TimedOut = new(1, 0, 0, Cancelled: true);
    private static readonly string[] Own = ["T.A", "T.B"];

    private static KillReread ForKill(RunResult? res, MutantPriors p = default, bool carried = false,
        bool ranFresh = false, bool aborting = false) => RecheckPlan.ForKill(res, p, carried, ranFresh, aborting);

    private static SurvivorPlan ForSurvivor(RunResult? res, MutantPriors p = default,
        bool checks = true, bool carried = false, bool ranFresh = false, bool aborting = false,
        bool unreachedOn = true, bool firstTouchOn = true, string[]? file = null, bool firstTouchShelved = false) =>
        RecheckPlan.ForSurvivor(res, coveringTests: 2, p, checks, carried, ranFresh, aborting, unreachedOn, firstTouchOn,
            Own, () => file ?? throw new InvalidOperationException("the file's tests were asked for"),
            firstTouchShelved);

    [Test]
    public async Task A_failure_first_thrown_in_an_earlier_run_is_carried()
    {
        await Assert.That(RecheckPlan.IsCarried(Failed with { CarriedFrom = 7 })).IsTrue();
        await Assert.That(RecheckPlan.IsCarried(TimedOut with { CarriedFrom = 7 })).IsTrue();
        await Assert.That(RecheckPlan.IsCarried(Passed with { CarriedFrom = 7 })).IsFalse();
        await Assert.That(RecheckPlan.IsCarried(Failed)).IsFalse();
    }

    [Test]
    public async Task A_kill_the_history_trusts_by_the_same_test_was_seen_before()
    {
        var trusted = new MutantPriors(TrustedKill: true, KnownKillers: ["T.Kills"]);

        await Assert.That(RecheckPlan.SeenBefore(Failed, trusted)).IsTrue();
        await Assert.That(RecheckPlan.SeenBefore(Failed with { KilledBy = "T.Other" }, trusted)).IsFalse();
        await Assert.That(RecheckPlan.SeenBefore(Failed, trusted with { TrustedKill = false })).IsFalse();
        await Assert.That(RecheckPlan.SeenBefore(TimedOut, trusted)).IsFalse();
    }

    [Test]
    public async Task A_warm_first_kill_is_reread_before_an_off_flow_one()
    {
        var both = new MutantPriors(WarmFirst: true, RereadKill: true);

        await Assert.That(ForKill(Failed, both)).IsEqualTo(KillReread.WarmFirst);
        // A timeout, or no answer at all, is read again too.
        await Assert.That(ForKill(TimedOut, both)).IsEqualTo(KillReread.WarmFirst);
        await Assert.That(ForKill(null, both)).IsEqualTo(KillReread.WarmFirst);
        // Type-initialization code routed warm-first is not: the cold run reads it anyway.
        await Assert.That(ForKill(Failed, both with { TypeInitFirst = true })).IsEqualTo(KillReread.OffFlow);
    }

    [Test]
    public async Task An_off_flow_kill_is_reread_only_when_its_test_never_reached_the_mutant_on_its_own_flow()
    {
        var offFlow = new MutantPriors(RereadKill: true, OffFlowTests: ["T.Kills"]);
        var other = Failed with { KilledBy = "T.OnFlow" };

        await Assert.That(ForKill(Failed, offFlow)).IsEqualTo(KillReread.OffFlow);
        await Assert.That(ForKill(other, offFlow)).IsEqualTo(KillReread.None);
        await Assert.That(ForKill(Failed, offFlow with { OffFlowTests = [] })).IsEqualTo(KillReread.None);
        // A timeout, or no answer at all, names no test.
        await Assert.That(ForKill(TimedOut, offFlow)).IsEqualTo(KillReread.OffFlow);
        await Assert.That(ForKill(null, offFlow with { OffFlowTests = [] })).IsEqualTo(KillReread.OffFlow);
        // Last run's survivor is still read again, whichever test kills it.
        await Assert.That(ForKill(other, offFlow with { SurvivedLastRun = true })).IsEqualTo(KillReread.Survivor);
    }

    [Test]
    public async Task A_kill_seen_before_is_not_reread_but_last_runs_survivor_is()
    {
        var seen = new MutantPriors(WarmFirst: true, RereadKill: true, TrustedKill: true, KnownKillers: ["T.Kills"]);

        await Assert.That(ForKill(Failed, seen)).IsEqualTo(KillReread.None);
        await Assert.That(ForKill(Failed, seen with { SurvivedLastRun = true })).IsEqualTo(KillReread.Survivor);
        await Assert.That(ForKill(Failed, new MutantPriors(SurvivedLastRun: true))).IsEqualTo(KillReread.Survivor);
    }

    [Test]
    public async Task A_pass_a_carried_reading_a_fresh_worker_or_an_abort_gets_no_kill_reread()
    {
        var all = new MutantPriors(WarmFirst: true, RereadKill: true, SurvivedLastRun: true);

        await Assert.That(ForKill(Passed, all)).IsEqualTo(KillReread.None);
        await Assert.That(ForKill(Failed, all, carried: true)).IsEqualTo(KillReread.None);
        await Assert.That(ForKill(Failed, all, ranFresh: true)).IsEqualTo(KillReread.None);
        await Assert.That(ForKill(TimedOut, all, ranFresh: true)).IsEqualTo(KillReread.None);
        await Assert.That(ForKill(null, all, ranFresh: true)).IsEqualTo(KillReread.None);
        await Assert.That(ForKill(Failed, new MutantPriors(RereadKill: true), ranFresh: true)).IsEqualTo(
            KillReread.None);
        await Assert.That(ForKill(Failed, new MutantPriors(SurvivedLastRun: true), ranFresh: true))
            .IsEqualTo(KillReread.None);
        await Assert.That(ForKill(Failed, all, aborting: true)).IsEqualTo(KillReread.None);
    }

    [Test]
    public async Task PlanKill_tracks_whether_an_initial_fresh_reading_already_satisfied_the_reread()
    {
        var warmFirst = new MutantPriors(WarmFirst: true);
        var offFlow = new MutantPriors(RereadKill: true);
        var survivor = new MutantPriors(SurvivedLastRun: true);
        var trusted = new MutantPriors(WarmFirst: true, TrustedKill: true, KnownKillers: ["T.Kills"]);

        // First run in a fresh worker: skips spawning a second worker, and records the satisfied rule.
        await Assert.That(RecheckPlan.PlanKill(Failed, warmFirst, carried: false, ranFresh: true, aborting: false))
            .IsEqualTo((KillReread.None, KillReread.WarmFirst));
        await Assert.That(RecheckPlan.PlanKill(Failed, offFlow, carried: false, ranFresh: true, aborting: false))
            .IsEqualTo((KillReread.None, KillReread.OffFlow));
        await Assert.That(RecheckPlan.PlanKill(Failed, survivor, carried: false, ranFresh: true, aborting: false))
            .IsEqualTo((KillReread.None, KillReread.Survivor));

        // After a same-worker retry (ranFresh cleared to false): still schedules the fresh re-read.
        await Assert.That(RecheckPlan.PlanKill(Failed, offFlow, carried: false, ranFresh: false, aborting: false))
            .IsEqualTo((KillReread.OffFlow, KillReread.None));

        // Ordinary warm kills and history-trusted kills record no fresh-kill rule.
        await Assert.That(RecheckPlan.PlanKill(Failed, default, carried: false, ranFresh: true, aborting: false))
            .IsEqualTo((KillReread.None, KillReread.None));
        await Assert.That(RecheckPlan.PlanKill(Failed, trusted, carried: false, ranFresh: true, aborting: false))
            .IsEqualTo((KillReread.None, KillReread.None));
    }

    [Test]
    public async Task A_survivor_last_run_killed_is_read_again_in_any_sweep()
    {
        var killed = new MutantPriors(KilledLastRun: true);

        await Assert.That(ForSurvivor(Passed, killed).Read).IsEqualTo(SurvivorRead.LastRunKill);
        await Assert.That(ForSurvivor(Passed, killed, checks: false).Read)
            .IsEqualTo(SurvivorRead.LastRunKill);
        await Assert.That(ForSurvivor(Passed, killed, aborting: true).Read).IsEqualTo(SurvivorRead.None);
        await Assert.That(ForSurvivor(Passed, killed with { WarmFirst = true }).Read).IsEqualTo(SurvivorRead.None);
        await Assert.That(ForSurvivor(Passed, killed, carried: true).Read).IsEqualTo(SurvivorRead.None);
    }

    [Test]
    public async Task Only_a_survivor_that_ran_every_covering_test_is_planned()
    {
        var underRan = Passed with { Passed = 1 };

        await Assert.That(ForSurvivor(underRan, new MutantPriors(KilledLastRun: true))).IsEqualTo(Nothing);
        await Assert.That(ForSurvivor(Failed, new MutantPriors(KilledLastRun: true))).IsEqualTo(Nothing);
        await Assert.That(ForSurvivor(null, new MutantPriors(KilledLastRun: true))).IsEqualTo(Nothing);
    }

    [Test]
    public async Task A_warm_survivor_whose_point_some_tests_did_not_run_is_read_fresh_or_kept_unread()
    {
        var unreached = Passed with { Reach = new Reach(1) };

        await Assert.That(ForSurvivor(unreached).Read).IsEqualTo(SurvivorRead.Unreached);
        await Assert.That(ForSurvivor(unreached, unreachedOn: false)).IsEqualTo(Nothing with { Unread = true });
        // Not in another sweep. On the way out nothing will read it again, so the history must not take it.
        await Assert.That(ForSurvivor(unreached, checks: false)).IsEqualTo(Nothing);
        await Assert.That(ForSurvivor(unreached, aborting: true)).IsEqualTo(Nothing with { Unread = true });
        // A last-run kill's read covers it.
        await Assert.That(ForSurvivor(unreached, new MutantPriors(KilledLastRun: true)).Read)
            .IsEqualTo(SurvivorRead.LastRunKill);
    }

    [Test]
    public async Task A_survivor_read_first_in_a_fresh_worker_whose_point_never_ran_goes_cold()
    {
        var never = Passed with { Reach = new Reach(-1) };

        await Assert.That(ForSurvivor(never, ranFresh: true)).IsEqualTo(Nothing with { UnreachedFirstFresh = true });
        await Assert.That(ForSurvivor(never, ranFresh: true, unreachedOn: false)).IsEqualTo(Nothing);
        // Some of its tests skipping the point, in a fresh worker, is no cache's doing: nothing to read.
        await Assert.That(ForSurvivor(Passed with { Reach = new Reach(1) }, ranFresh: true)).IsEqualTo(Nothing);
    }

    [Test]
    public async Task A_first_touch_survivor_left_warm_is_read_with_its_files_tests()
    {
        var leftWarm = new MutantPriors(FirstTouchLeftWarm: true);
        string[] file = ["T.A", "T.B", "T.C"];

        var plan = ForSurvivor(Passed with { Reach = new Reach(1) }, leftWarm, file: file);
        await Assert.That(plan.Read).IsEqualTo(SurvivorRead.FirstTouch);
        await Assert.That(plan.FileTests).IsEquivalentTo(file);
        // Read first in a fresh worker with the same tests, there is nothing a second read would add; with others,
        // there is.
        await Assert.That(ForSurvivor(Passed, leftWarm, ranFresh: true, file: Own)).IsEqualTo(Nothing);
        await Assert.That(ForSurvivor(Passed, leftWarm, ranFresh: true, file: file).Read)
            .IsEqualTo(SurvivorRead.FirstTouch);
    }

    [Test]
    public async Task A_survivor_re_decided_after_a_carried_failure_is_planned_as_one_first_read_in_a_fresh_worker()
    {
        var never = Passed with { Reach = new Reach(-1) };
        var leftWarm = new MutantPriors(FirstTouchLeftWarm: true);

        await Assert.That(ForSurvivor(Passed, carried: true)).IsEqualTo(Nothing);
        await Assert.That(ForSurvivor(never, carried: true)).IsEqualTo(Nothing with { UnreachedFirstFresh = true });
        await Assert.That(ForSurvivor(Passed, leftWarm, carried: true, file: ["T.A", "T.B", "T.C"]).Read)
            .IsEqualTo(SurvivorRead.FirstTouch);
        await Assert.That(ForSurvivor(Passed, leftWarm, carried: true, file: Own)).IsEqualTo(Nothing);
    }

    [Test]
    public async Task A_first_touch_survivor_last_run_killed_reads_its_files_tests()
    {
        var plan = ForSurvivor(Passed, new MutantPriors(FirstTouchLeftWarm: true, KilledLastRun: true),
            file: ["T.A", "T.B", "T.C"]);

        await Assert.That(plan.Read).IsEqualTo(SurvivorRead.LastRunKill);
        await Assert.That(plan.FileRead).IsTrue();
    }

    [Test]
    public async Task A_first_touch_survivor_with_the_read_off_or_aborting_is_kept_unread()
    {
        var leftWarm = new MutantPriors(FirstTouchLeftWarm: true);

        await Assert.That(ForSurvivor(Passed, leftWarm, firstTouchOn: false)).IsEqualTo(Nothing with { Unread = true });
        await Assert.That(ForSurvivor(Passed, leftWarm, aborting: true)).IsEqualTo(Nothing with { Unread = true });
        // A last-run kill is still read, with its own tests.
        var killed = ForSurvivor(Passed, leftWarm with { KilledLastRun = true }, firstTouchOn: false);
        await Assert.That(killed.Read).IsEqualTo(SurvivorRead.LastRunKill);
        await Assert.That(killed.FileRead).IsFalse();
    }

    [Test]
    public async Task A_shelved_first_touch_survivor_is_kept_unread_without_asking_for_file_tests()
    {
        var leftWarm = new MutantPriors(FirstTouchLeftWarm: true);

        var plan = ForSurvivor(Passed, leftWarm, firstTouchShelved: true);
        await Assert.That(plan).IsEqualTo(Nothing with { Unread = true, FirstTouchShelved = true });
        await Assert.That(plan.Read).IsEqualTo(SurvivorRead.None);
        await Assert.That(plan.FileRead).IsFalse();
    }

    [Test]
    public async Task A_last_run_kill_is_not_shelved_even_when_its_file_is_shelved()
    {
        var killedLeftWarm = new MutantPriors(FirstTouchLeftWarm: true, KilledLastRun: true);
        string[] file = ["T.A", "T.B", "T.C"];

        var plan = ForSurvivor(Passed, killedLeftWarm, file: file, firstTouchShelved: true);
        await Assert.That(plan.Read).IsEqualTo(SurvivorRead.LastRunKill);
        await Assert.That(plan.FileTests).IsEquivalentTo(file);
        await Assert.That(plan.Unread).IsFalse();
        await Assert.That(plan.FirstTouchShelved).IsFalse();
    }

    [Test]
    public async Task A_non_first_touch_survivor_ignores_first_touch_shelving()
    {
        await Assert.That(ForSurvivor(Passed, firstTouchShelved: true)).IsEqualTo(Nothing);
        await Assert.That(ForSurvivor(Passed with { Reach = new Reach(1) }, firstTouchShelved: true).Read)
            .IsEqualTo(SurvivorRead.Unreached);
    }

    private static readonly SurvivorPlan Nothing = new(SurvivorRead.None, null, false, false);
}
