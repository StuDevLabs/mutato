using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The sweep's time-left estimate. Warm progress is weighed by each mutant's predicted cost rather than
/// counted, because the warm queue runs longest-first: a count-based rate taken early reads the slowest mutants as
/// typical and overstates the rest of the run many times over. Cold runs overlap the warm lanes, so time left is
/// whichever of the two halves finishes last; while the lanes run, the cold runs share the CPU and crawl, and speed
/// up to their own estimate once the lanes drain. A kill and a survivor are priced apart, and the estimate is only firm while the recent pace bears it out; <see cref="SweepEtaReplayTests"/> replays whole sweeps.
/// </summary>
public class SweepEtaTests
{
    private static Dictionary<int, double> Predicted(params (int Id, double Ms)[] rows) =>
        rows.ToDictionary(r => r.Id, r => r.Ms);

    /// <summary>A lane starts a mutant and finishes it; only a skipped one finishes without a start.</summary>
    private static void Ran(SweepEta eta, int id, int lane, bool survived, double nowMs)
    {
        eta.WarmStarted(id, lane, nowMs);
        eta.WarmFinished(id, lane, survived, nowMs);
    }

    // One wide mutant first (as LPT dispatches it), then forty cheap ones.
    private static Dictionary<int, double> LptShape() =>
        Predicted([(1, 600), .. Enumerable.Range(2, 40).Select(i => (i, 10.0))]);

    [Test]
    public async Task No_estimate_before_the_warm_lanes_have_shown_a_rate()
    {
        var eta = new SweepEta(LptShape(), coldCount: 0, coldRunMs: 0, coldSlots: 1, TimeProvider.System);
        await Assert.That(eta.Remaining(nowMs: 60_000)).IsNull();

        // Done a share of the predicted work, but too soon after the start to call it a rate.
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);
        await Assert.That(eta.Remaining(nowMs: 5_000)).IsNull();
        await Assert.That(eta.Remaining(nowMs: 20_000)).IsNotNull();
    }

    [Test]
    public async Task Warm_time_left_scales_by_predicted_cost_not_by_count()
    {
        var eta = new SweepEta(LptShape(), coldCount: 0, coldRunMs: 0, coldSlots: 1, TimeProvider.System);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);

        // 600 of 1000 predicted ms took 20 s, so the other 400 take ~13.3 s. Counting mutants would say 1 of 41
        // took 20 s and predict 800 s.
        var left = eta.Remaining(nowMs: 20_000)!.Value;
        await Assert.That(left.TotalSeconds).IsBetween(13.0, 13.7);
    }

    [Test]
    public async Task A_requeued_mutant_gives_back_its_share()
    {
        var eta = new SweepEta(LptShape(), coldCount: 0, coldRunMs: 0, coldSlots: 1, TimeProvider.System);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);
        Ran(eta, 2, lane: 0, survived: false, nowMs: 0);
        eta.WarmRequeued(2);

        var left = eta.Remaining(nowMs: 20_000)!.Value;
        await Assert.That(left.TotalSeconds).IsBetween(13.0, 13.7);
    }

    [Test]
    public async Task Unmeasured_predictions_fall_back_to_counting_mutants()
    {
        // No case was timed (a host that measured nothing): every prediction is zero.
        var eta = new SweepEta(
            Predicted((1, 0), (2, 0), (3, 0), (4, 0)),
            coldCount: 0,
            coldRunMs: 0,
            coldSlots: 1,
            TimeProvider.System);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);

        var left = eta.Remaining(nowMs: 20_000)!.Value;
        await Assert.That(left.TotalSeconds).IsEqualTo(60);
    }

    [Test]
    public async Task Cold_runs_before_any_finish_cost_the_estimate_spread_over_the_slots()
    {
        var eta = new SweepEta(LptShape(), coldCount: 9, coldRunMs: 10_000, coldSlots: 3, TimeProvider.System);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);

        // Warm says ~13 s; nine 10 s cold runs, three at a time, say 30 s. The halves overlap, so the later wins.
        var left = eta.Remaining(nowMs: 20_000)!.Value;
        await Assert.That(left.TotalSeconds).IsEqualTo(30);
    }

    [Test]
    public async Task Cold_runs_crawl_at_their_observed_rate_until_the_lanes_drain_then_run_at_their_estimate()
    {
        var eta = new SweepEta(LptShape(), coldCount: 10, coldRunMs: 10_000, coldSlots: 2, TimeProvider.System);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);
        eta.ColdStarted(1, nowMs: 0);
        eta.ColdStarted(2, nowMs: 0);
        eta.ColdFinished(1, nowMs: 10_000);
        eta.ColdFinished(2, nowMs: 20_000);

        // Warm has ~13.3 s left, in which cold finishes 1.33 more at 1 per 10 s. The other 6.67 then run two at a
        // time at 10 s each: 4 rounds, 40 s. Holding the crawl would say 80 s.
        var left = eta.Remaining(nowMs: 20_000)!.Value;
        await Assert.That(left.TotalSeconds).IsBetween(53.0, 53.7);
    }

    [Test]
    public async Task A_cold_queue_the_crawl_clears_before_the_lanes_drain_takes_its_observed_rate()
    {
        var eta = new SweepEta(LptShape(), coldCount: 4, coldRunMs: 10_000, coldSlots: 2, TimeProvider.System);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);
        eta.ColdStarted(1, nowMs: 0);
        eta.ColdFinished(1, nowMs: 5_000);
        eta.ColdStarted(2, nowMs: 5_000);
        eta.ColdFinished(2, nowMs: 10_000);
        eta.ColdStarted(3, nowMs: 10_000);
        eta.ColdFinished(3, nowMs: 15_000);

        // 1 left at 3 per 20 s: ~6.7 s, inside warm's ~13.3 s, which wins.
        var left = eta.Remaining(nowMs: 15_000 + 5_000)!.Value;
        await Assert.That(left.TotalSeconds).IsBetween(13.0, 13.7);
    }

    [Test]
    public async Task Just_after_the_lanes_drain_the_estimate_stands_until_a_round_of_slots_has_finished()
    {
        // The first runs to finish after the lanes drain started before it, so one quick finish is no rate.
        var eta = new SweepEta(
            Predicted((1, 100)),
            coldCount: 10,
            coldRunMs: 10_000,
            coldSlots: 2,
            TimeProvider.System);
        eta.ColdStarted(1, nowMs: 0);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);
        eta.WarmPhaseDone(nowMs: 40_000);
        eta.ColdFinished(1, nowMs: 41_000);

        // 9 left, two at a time at 10 s: 5 rounds, 50 s. Reading 1 run in 1 s as the rate would say 9 s.
        var left = eta.Remaining(nowMs: 41_000)!.Value;
        await Assert.That(left.TotalSeconds).IsEqualTo(50);
    }

    [Test]
    public async Task A_warm_first_survivor_joining_the_cold_queue_adds_a_run()
    {
        var eta = new SweepEta(LptShape(), coldCount: 2, coldRunMs: 10_000, coldSlots: 1, TimeProvider.System);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);
        eta.ColdQueued();

        var left = eta.Remaining(nowMs: 20_000)!.Value;
        await Assert.That(left.TotalSeconds).IsEqualTo(30);
    }

    [Test]
    public async Task After_the_warm_lanes_drain_the_cold_rate_is_read_from_then_on()
    {
        // During the warm phase the cold runs share the CPU and crawl; once the lanes drain they speed up, and the
        // estimate should follow the new pace rather than average it with the old one.
        var eta = new SweepEta(Predicted((1, 100)), coldCount: 6, coldRunMs: 1_000, coldSlots: 2, TimeProvider.System);
        eta.ColdStarted(1, nowMs: 0);
        eta.ColdFinished(1, nowMs: 30_000);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);
        eta.WarmPhaseDone(nowMs: 40_000);
        eta.ColdStarted(2, nowMs: 40_000);
        eta.ColdStarted(3, nowMs: 40_000);
        eta.ColdFinished(2, nowMs: 45_000);
        eta.ColdFinished(3, nowMs: 50_000);

        // 2 runs in the 10 s since the lanes drained, 3 to go: 15 s. The whole-run rate (3 in 50 s) would say 50 s.
        var left = eta.Remaining(nowMs: 50_000)!.Value;
        await Assert.That(left.TotalSeconds).IsEqualTo(15);
    }

    [Test]
    public async Task Runs_in_flight_when_the_lanes_drain_set_no_rate_when_they_finish()
    {
        // Both slots were busy when the lanes drained, and both finish a moment later. That is no reading of the
        // uncontended pace: 8 runs left still take four 10 s rounds.
        var eta = new SweepEta(
            Predicted((1, 100)),
            coldCount: 10,
            coldRunMs: 10_000,
            coldSlots: 2,
            TimeProvider.System);
        eta.ColdStarted(1, nowMs: 30_000);
        eta.ColdStarted(2, nowMs: 35_000);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);
        eta.WarmPhaseDone(nowMs: 40_000);
        eta.ColdFinished(1, nowMs: 40_001);
        eta.ColdFinished(2, nowMs: 40_002);

        var left = eta.Remaining(nowMs: 40_002)!.Value;
        await Assert.That(left.TotalSeconds).IsEqualTo(40);
    }

    [Test]
    public async Task The_post_drain_rate_is_read_from_when_the_overlapping_runs_finished()
    {
        var eta = new SweepEta(
            Predicted((1, 100)),
            coldCount: 10,
            coldRunMs: 10_000,
            coldSlots: 2,
            TimeProvider.System);
        eta.ColdStarted(1, nowMs: 30_000);
        eta.ColdStarted(2, nowMs: 35_000);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);
        eta.WarmPhaseDone(nowMs: 40_000);
        eta.ColdFinished(1, nowMs: 41_000);
        eta.ColdFinished(2, nowMs: 42_000);
        eta.ColdStarted(3, nowMs: 42_000);
        eta.ColdStarted(4, nowMs: 42_000);
        eta.ColdFinished(3, nowMs: 48_000);
        eta.ColdFinished(4, nowMs: 54_000);

        // 2 runs in the 12 s since the overlapping batch finished, 6 to go: 36 s.
        var left = eta.Remaining(nowMs: 54_000)!.Value;
        await Assert.That(left.TotalSeconds).IsEqualTo(36);
    }

    [Test]
    public async Task A_run_in_flight_at_the_drain_is_known_by_its_id_whatever_finishes_first()
    {
        // 1 and 2 were running when the lanes drained. 3 starts in 1's slot and beats 2 home, so counting the first
        // two finishes as the drain's batch would end it at 43 s and read 2's finish, and 4's, as the new pace.
        var eta = new SweepEta(
            Predicted((1, 100)),
            coldCount: 10,
            coldRunMs: 10_000,
            coldSlots: 2,
            TimeProvider.System);
        eta.ColdStarted(1, nowMs: 30_000);
        eta.ColdStarted(2, nowMs: 35_000);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);
        eta.WarmPhaseDone(nowMs: 40_000);
        eta.ColdFinished(1, nowMs: 41_000);
        eta.ColdStarted(3, nowMs: 41_000);
        eta.ColdFinished(3, nowMs: 43_000);
        eta.ColdStarted(4, nowMs: 43_000);
        eta.ColdFinished(2, nowMs: 50_000);
        eta.ColdFinished(4, nowMs: 50_500);

        // The drain's batch ended at 50 s, and 4 started before that, so no run yet lies wholly after it: 6 left on
        // the estimate, 3 rounds of 10 s. The miscount would read 2 runs in 7.5 s and say 22.5 s.
        var left = eta.Remaining(nowMs: 50_500)!.Value;
        await Assert.That(left.TotalSeconds).IsEqualTo(30);
    }

    [Test]
    public async Task A_pass_after_the_sweep_counts_until_it_ends()
    {
        // A snapshot pass that reruns survivors in fresh workers long after the last cold run must not read
        // "<1m left" throughout.
        var eta = new SweepEta(Predicted((1, 100)), coldCount: 0, coldRunMs: 0, coldSlots: 1, TimeProvider.System);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);
        eta.WarmPhaseDone(nowMs: 20_000);
        await Assert.That(eta.Remaining(nowMs: 20_000)).IsEqualTo(TimeSpan.Zero);

        // Before a round of slots has finished, the estimate: 10 runs, 2 at a time, 3 s each.
        eta.PassStarted("snapshots", count: 10, runMs: 3_000, slots: 2, nowMs: 20_000);
        await Assert.That(eta.Remaining(nowMs: 20_000)!.Value.TotalSeconds).IsEqualTo(15);
        await Assert.That(eta.Read(nowMs: 20_000)!.Value.Queued).IsEqualTo(10);
        await Assert.That(eta.Pass).IsEqualTo(new SweepEta.PassProgress("snapshots", 0, 10));

        // Once a round has, the pass's own rate: 2 runs in 1 s leaves 8 at 0.5 s.
        eta.PassFinishedOne(nowMs: 20_800);
        eta.PassFinishedOne(nowMs: 21_000);
        await Assert.That(eta.Remaining(nowMs: 21_000)!.Value.TotalSeconds).IsEqualTo(4);
        await Assert.That(eta.Pass).IsEqualTo(new SweepEta.PassProgress("snapshots", 2, 10));

        eta.PassEnded();
        await Assert.That(eta.Remaining(nowMs: 21_000)).IsEqualTo(TimeSpan.Zero);
        await Assert.That(eta.Pass).IsNull();
    }

    [Test]
    public async Task A_pass_adds_to_what_the_sweep_has_left()
    {
        // A suite can still have cold runs when a pass starts: each adds to the other.
        var eta = new SweepEta(Predicted((1, 100)), coldCount: 2, coldRunMs: 10_000, coldSlots: 1, TimeProvider.System);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);
        eta.WarmPhaseDone(nowMs: 20_000);
        eta.PassStarted("snapshots", count: 4, runMs: 1_000, slots: 4, nowMs: 20_000);

        await Assert.That(eta.Remaining(nowMs: 20_000)!.Value.TotalSeconds).IsEqualTo(21);
    }

    [Test]
    public async Task Nothing_left_reads_zero()
    {
        var eta = new SweepEta(Predicted((1, 100)), coldCount: 1, coldRunMs: 1_000, coldSlots: 1, TimeProvider.System);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 0);
        eta.WarmPhaseDone(nowMs: 20_000);
        eta.ColdStarted(1, nowMs: 20_000);
        eta.ColdFinished(1, nowMs: 21_000);

        await Assert.That(eta.Remaining(nowMs: 21_000)).IsEqualTo(TimeSpan.Zero);
    }

    [Test]
    public async Task Light_mutants_that_cost_more_than_predicted_are_priced_at_what_the_latest_kills_took()
    {
        // Ten wide mutants cost what they were predicted to; then the light ones, predicted at 1 ms, take 2 s each
        // (a replay, a fresh worker). By predicted cost the 80 left are 0.1% of the work, so the projection says
        // nothing is left; 80 runs at 2 s each on one lane say 160 s.
        var eta = new SweepEta(
            Predicted([
                .. Enumerable.Range(1, 10).Select(i => (i, 10_000.0)),
                .. Enumerable.Range(11, 100).Select(i => (i, 1.0))
            ]),
            coldCount: 0, coldRunMs: 0, coldSlots: 1, TimeProvider.System);
        double now = 0;
        for (var id = 1; id <= 30; id++)
        {
            now += id <= 10 ? 10_000 : 2_000;
            Ran(eta, id, lane: 0, survived: false, nowMs: now);
        }

        var left = eta.Remaining(now)!.Value;
        await Assert.That(left.TotalSeconds).IsBetween(155.0, 160.0);
    }

    [Test]
    public async Task The_queue_is_shared_by_the_lanes_still_at_work_not_every_lane_seen()
    {
        // Eight lanes run the wide mutants, then the sweep shrinks to one lane (memory), which runs the light ones at
        // 2 s each. The 200 still queued take 400 s on that one lane; sharing them over the eight lanes once
        // seen would say 50 s.
        var eta = new SweepEta(
            Predicted([
                .. Enumerable.Range(1, 80).Select(i => (i, 10_000.0)),
                .. Enumerable.Range(81, 300).Select(i => (i, 1.0))
            ]),
            coldCount: 0, coldRunMs: 0, coldSlots: 1, TimeProvider.System);
        var id = 1;
        for (var round = 1; round <= 10; round++)
        {
            for (var lane = 0; lane < 8; lane++)
            {
                Ran(eta, id++, lane, survived: false, nowMs: round * 10_000.0);
            }
        }

        double now = 100_000;
        for (var k = 0; k < 100; k++)
        {
            now += 2_000;
            Ran(eta, id++, lane: 0, survived: false, nowMs: now);
        }

        var reading = eta.Read(now)!.Value;
        await Assert.That(reading.Queued).IsEqualTo(200);
        await Assert.That(reading.Left.TotalSeconds).IsBetween(390.0, 400.0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Mutants_queued_with_nothing_predicted_are_still_left_to_run(bool survived)
    {
        // The light ones have no measured covering test, so all the predicted work is done once the wide ones are.
        // The 80 still queued cost 2 s each all the same: that is 160 s, not a firm zero.
        var eta = new SweepEta(
            Predicted([
                .. Enumerable.Range(1, 10).Select(i => (i, 10_000.0)),
                .. Enumerable.Range(11, 100).Select(i => (i, 0.0))
            ]),
            coldCount: 0, coldRunMs: 0, coldSlots: 1, TimeProvider.System);
        double now = 0;
        for (var id = 1; id <= 30; id++)
        {
            now += id <= 10 ? 10_000 : 2_000;
            Ran(eta, id, lane: 0, survived, nowMs: now);
        }

        var reading = eta.Read(now)!.Value;
        await Assert.That(reading.Queued).IsEqualTo(80);
        await Assert.That(reading.Left.TotalSeconds).IsBetween(155.0, 160.0);
    }

    [Test]
    public async Task Mutants_a_lane_skips_do_not_price_the_ones_it_runs()
    {
        // Twenty kills at 2 s each, then the lane skips a hundred mutants the cold runs claimed. The 80 left still cost
        // 2 s each; timing the skips as kills would say they cost nothing.
        var eta = new SweepEta(Predicted([.. Enumerable.Range(1, 200).Select(i => (i, 100.0))]), coldCount: 0,
            coldRunMs: 0, coldSlots: 1, TimeProvider.System);
        for (var id = 1; id <= 20; id++)
        {
            Ran(eta, id, lane: 0, survived: false, nowMs: id * 2_000.0);
        }

        for (var id = 21; id <= 120; id++)
        {
            eta.WarmFinished(id, lane: 0, survived: false, nowMs: 40_000);
        }

        var reading = eta.Read(nowMs: 40_000)!.Value;
        await Assert.That(reading.Queued).IsEqualTo(80);
        await Assert.That(reading.Left.TotalSeconds).IsBetween(155.0, 165.0);
        await Assert.That(reading.Firm).IsTrue();
    }

    [Test]
    public async Task A_rate_the_recent_pace_does_not_bear_out_is_no_firm_estimate()
    {
        // The projection says 13 s for the forty cheap mutants left; the last 30 s saw one finish, so at that pace
        // the forty would take 20 minutes. That is no time to promise: the line shows the queue.
        var eta = new SweepEta(LptShape(), coldCount: 3, coldRunMs: 1_000, coldSlots: 3, TimeProvider.System);
        Ran(eta, 1, lane: 0, survived: false, nowMs: 20_000);

        var reading = eta.Read(nowMs: 20_000)!.Value;
        await Assert.That(reading.Firm).IsFalse();
        await Assert.That(reading.Queued).IsEqualTo(43);
        await Assert.That(reading.Left.TotalSeconds).IsBetween(13.0, 13.7);
    }

    [Test]
    public async Task An_estimate_is_not_firm_while_what_a_survivor_costs_is_a_guess()
    {
        // Lane 0 kills light mutants at 100 ms each, and the pace agrees with that. But lane 1 is 30 s into a mutant
        // that looks like a survivor, and none has finished to say whether it costs its 32 s or several times that.
        var eta = new SweepEta(
            Predicted([(1, 32_000), .. Enumerable.Range(2, 400).Select(i => (i, 100.0))]),
            coldCount: 0, coldRunMs: 0, coldSlots: 1, TimeProvider.System);
        eta.WarmStarted(1, lane: 1, nowMs: 0);
        for (var id = 2; id <= 301; id++)
        {
            Ran(eta, id, lane: 0, survived: false, nowMs: (id - 1) * 100.0);
        }

        await Assert.That(eta.Read(nowMs: 30_000)!.Value.Firm).IsFalse();

        // It finishes near its prediction: now a survivor has a price.
        eta.WarmFinished(1, lane: 1, survived: true, nowMs: 32_000);
        await Assert.That(eta.Read(nowMs: 32_000)!.Value.Firm).IsTrue();
    }

    [Test]
    public async Task An_estimate_far_over_the_recent_pace_is_no_firm_estimate()
    {
        // The lanes took 400 light mutants first, half of them survivors, at 100 ms each as predicted; ten wide ones wait
        // behind (held for a recheck, or for a fresh worker). At the light ones' pace the ten take a second, and nothing
        // yet says the wide ones cost what they were predicted to. The line shows the queue.
        var eta = new SweepEta(
            Predicted([
                .. Enumerable.Range(1, 400).Select(i => (i, 100.0)),
                .. Enumerable.Range(401, 10).Select(i => (i, 30_000.0))
            ]),
            coldCount: 0, coldRunMs: 0, coldSlots: 1, TimeProvider.System);
        for (var id = 1; id <= 400; id++)
        {
            Ran(eta, id, lane: 0, survived: id % 2 == 0, nowMs: id * 100.0);
        }

        // Half of ten at 30 s: 150 s, and a little less for the prior's share of survivors.
        var reading = eta.Read(nowMs: 40_000)!.Value;
        await Assert.That(reading.Left.TotalSeconds).IsBetween(130.0, 155.0);
        await Assert.That(reading.Firm).IsFalse();
        await Assert.That(SweepEta.Describe(reading)).IsEqualTo("10 queued, ~3m by prediction");
    }

    [Test]
    public async Task A_kill_and_a_survivor_are_priced_apart()
    {
        // Sixty mutants predicted at 1 s: a third survive and take 2 s, the rest die in 100 ms. The 60 left take the
        // same: 44 s. That is also what the mutants so far took, but the next ones are predicted at 8 s, where a
        // survivor costs eight times as much and a kill twice. Pricing all of it by one ratio would say eight times.
        var eta = new SweepEta(
            Predicted([
                .. Enumerable.Range(1, 600).Select(i => (i, 1_000.0)),
                .. Enumerable.Range(601, 60).Select(i => (i, 8_000.0))
            ]),
            coldCount: 0, coldRunMs: 0, coldSlots: 1, TimeProvider.System);
        double now = 0;
        for (var id = 1; id <= 600; id++)
        {
            var survived = id % 3 == 0;
            now += survived ? 2_000 : 100;
            Ran(eta, id, lane: 0, survived, nowMs: now);
        }

        // 20 survivors at 16 s and 40 kills at 200 ms: 328 s, less what the prior shaves off the survivors' share.
        await Assert.That(eta.Remaining(now)!.Value.TotalSeconds).IsBetween(300.0, 330.0);
    }

    [Test]
    public async Task A_mutant_in_flight_long_after_a_kill_would_have_landed_is_priced_as_a_survivor()
    {
        // Lane 0 kills light mutants at 100 ms each while lane 1 is 20 s into one predicted at 60 s. Nothing has
        // survived yet, so only that one says there is most of a minute of work left.
        var eta = new SweepEta(
            Predicted([(1, 60_000), .. Enumerable.Range(2, 200).Select(i => (i, 100.0))]),
            coldCount: 0, coldRunMs: 0, coldSlots: 1, TimeProvider.System);
        eta.WarmStarted(1, lane: 1, nowMs: 0);
        for (var id = 2; id <= 201; id++)
        {
            eta.WarmStarted(id, lane: 0, nowMs: (id - 2) * 100.0);
            eta.WarmFinished(id, lane: 0, survived: false, nowMs: (id - 1) * 100.0);
        }

        // 40 s of it left, over the two lanes at work.
        await Assert.That(eta.Remaining(nowMs: 20_000)!.Value.TotalSeconds).IsEqualTo(20);
    }

    [Test]
    public async Task A_rate_the_recent_pace_bears_out_is_firm()
    {
        var eta = new SweepEta(Predicted([.. Enumerable.Range(1, 40).Select(i => (i, 100.0))]), coldCount: 0,
            coldRunMs: 0, coldSlots: 1, TimeProvider.System);
        for (var id = 1; id <= 20; id++)
        {
            Ran(eta, id, lane: 0, survived: false, nowMs: id * 1_000.0);
        }

        // Half done in 20 s at an even pace: 20 s left, by cost and by pace alike.
        var reading = eta.Read(nowMs: 20_000)!.Value;
        await Assert.That(reading.Firm).IsTrue();
        await Assert.That(reading.Left.TotalSeconds).IsEqualTo(20);
    }

    [Test]
    [Arguments(25 * 60, true, 4786, "~25m left")]
    [Arguments(7 * 60 + 1, false, 4786, "4786 queued, ~8m by prediction")]
    [Arguments(65 * 60, false, 4786, "4786 queued, ~1h05m by prediction")]
    [Arguments(42, false, 4786, "4786 queued")]
    public async Task Describe_gives_a_firm_time_or_the_queue_and_the_prediction(
        int seconds,
        bool firm,
        int queued,
        string expected) =>
        await Assert.That(SweepEta.Describe(new SweepEta.Reading(TimeSpan.FromSeconds(seconds), firm, queued)))
            .IsEqualTo(expected);

    [Test]
    [Arguments(0, "<1m")]
    [Arguments(42, "<1m")]
    [Arguments(90, "~2m")]
    [Arguments(25 * 60, "~25m")]
    [Arguments(2 * 3600 + 7 * 60, "~2h07m")]
    public async Task Format_rounds_to_what_a_reader_plans_around(int seconds, string expected) =>
        await Assert.That(SweepEta.Format(TimeSpan.FromSeconds(seconds))).IsEqualTo(expected);
}
