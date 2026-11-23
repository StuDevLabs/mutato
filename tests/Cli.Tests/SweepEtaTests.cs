using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The sweep's time-left estimate (#573). Warm progress is weighed by each mutant's predicted cost rather than
/// counted, because the warm queue runs longest-first: a count-based rate taken early reads the slowest mutants as
/// typical and overstates the rest of the run many times over. Cold runs overlap the warm lanes, so time left is
/// whichever of the two halves finishes last.
/// </summary>
public class SweepEtaTests
{
    private static Dictionary<int, double> Predicted(params (int Id, double Ms)[] rows) =>
        rows.ToDictionary(r => r.Id, r => r.Ms);

    // One wide mutant first (as LPT dispatches it), then forty cheap ones.
    private static Dictionary<int, double> LptShape() =>
        Predicted([(1, 600), .. Enumerable.Range(2, 40).Select(i => (i, 10.0))]);

    [Test]
    public async Task No_estimate_before_the_warm_lanes_have_shown_a_rate()
    {
        var eta = new SweepEta(LptShape(), coldCount: 0, coldRunMs: 0, coldSlots: 1);
        await Assert.That(eta.Remaining(nowMs: 60_000)).IsNull();

        // Done a share of the predicted work, but too soon after the start to call it a rate.
        eta.WarmFinished(1);
        await Assert.That(eta.Remaining(nowMs: 5_000)).IsNull();
        await Assert.That(eta.Remaining(nowMs: 20_000)).IsNotNull();
    }

    [Test]
    public async Task Warm_time_left_scales_by_predicted_cost_not_by_count()
    {
        var eta = new SweepEta(LptShape(), coldCount: 0, coldRunMs: 0, coldSlots: 1);
        eta.WarmFinished(1);

        // 600 of 1000 predicted ms took 20 s, so the other 400 take ~13.3 s. Counting mutants would say 1 of 41
        // took 20 s and predict 800 s.
        var left = eta.Remaining(nowMs: 20_000)!.Value;
        await Assert.That(left.TotalSeconds).IsBetween(13.0, 13.7);
    }

    [Test]
    public async Task A_requeued_mutant_gives_back_its_share()
    {
        var eta = new SweepEta(LptShape(), coldCount: 0, coldRunMs: 0, coldSlots: 1);
        eta.WarmFinished(1);
        eta.WarmFinished(2);
        eta.WarmRequeued(2);

        var left = eta.Remaining(nowMs: 20_000)!.Value;
        await Assert.That(left.TotalSeconds).IsBetween(13.0, 13.7);
    }

    [Test]
    public async Task Unmeasured_predictions_fall_back_to_counting_mutants()
    {
        // No case was timed (a host that measured nothing): every prediction is zero.
        var eta = new SweepEta(Predicted((1, 0), (2, 0), (3, 0), (4, 0)), coldCount: 0, coldRunMs: 0, coldSlots: 1);
        eta.WarmFinished(1);

        var left = eta.Remaining(nowMs: 20_000)!.Value;
        await Assert.That(left.TotalSeconds).IsEqualTo(60);
    }

    [Test]
    public async Task Cold_runs_before_any_finish_cost_the_estimate_spread_over_the_slots()
    {
        var eta = new SweepEta(LptShape(), coldCount: 9, coldRunMs: 10_000, coldSlots: 3);
        eta.WarmFinished(1);

        // Warm says ~13 s; nine 10 s cold runs, three at a time, say 30 s. The halves overlap, so the later wins.
        var left = eta.Remaining(nowMs: 20_000)!.Value;
        await Assert.That(left.TotalSeconds).IsEqualTo(30);
    }

    [Test]
    public async Task Cold_time_left_follows_the_observed_cold_rate_once_runs_finish()
    {
        var eta = new SweepEta(LptShape(), coldCount: 10, coldRunMs: 1_000, coldSlots: 4);
        eta.WarmFinished(1);
        eta.ColdStarted(nowMs: 0);
        eta.ColdFinished(nowMs: 10_000);
        eta.ColdFinished(nowMs: 20_000);

        // 2 runs in 20 s, 8 to go: 80 s, whatever the (optimistic) estimate said.
        var left = eta.Remaining(nowMs: 20_000)!.Value;
        await Assert.That(left.TotalSeconds).IsEqualTo(80);
    }

    [Test]
    public async Task A_warm_first_survivor_joining_the_cold_queue_adds_a_run()
    {
        var eta = new SweepEta(LptShape(), coldCount: 2, coldRunMs: 10_000, coldSlots: 1);
        eta.WarmFinished(1);
        eta.ColdQueued();

        var left = eta.Remaining(nowMs: 20_000)!.Value;
        await Assert.That(left.TotalSeconds).IsEqualTo(30);
    }

    [Test]
    public async Task After_the_warm_lanes_drain_the_cold_rate_is_read_from_then_on()
    {
        // During the warm phase the cold runs share the CPU and crawl; once the lanes drain they speed up, and the
        // estimate should follow the new pace rather than average it with the old one.
        var eta = new SweepEta(Predicted((1, 100)), coldCount: 6, coldRunMs: 1_000, coldSlots: 2);
        eta.ColdStarted(nowMs: 0);
        eta.ColdFinished(nowMs: 30_000);
        eta.WarmFinished(1);
        eta.WarmPhaseDone(nowMs: 40_000);
        eta.ColdFinished(nowMs: 45_000);
        eta.ColdFinished(nowMs: 50_000);

        // 2 runs in the 10 s since the lanes drained, 3 to go: 15 s. The whole-run rate (3 in 50 s) would say 50 s.
        var left = eta.Remaining(nowMs: 50_000)!.Value;
        await Assert.That(left.TotalSeconds).IsEqualTo(15);
    }

    [Test]
    public async Task Nothing_left_reads_zero()
    {
        var eta = new SweepEta(Predicted((1, 100)), coldCount: 1, coldRunMs: 1_000, coldSlots: 1);
        eta.WarmFinished(1);
        eta.WarmPhaseDone(nowMs: 20_000);
        eta.ColdStarted(nowMs: 20_000);
        eta.ColdFinished(nowMs: 21_000);

        await Assert.That(eta.Remaining(nowMs: 21_000)).IsEqualTo(TimeSpan.Zero);
    }

    [Test]
    [Arguments(0, "<1m")]
    [Arguments(42, "<1m")]
    [Arguments(90, "~2m")]
    [Arguments(25 * 60, "~25m")]
    [Arguments(2 * 3600 + 7 * 60, "~2h07m")]
    public async Task Format_rounds_to_what_a_reader_plans_around(int seconds, string expected) =>
        await Assert.That(SweepEta.Format(TimeSpan.FromSeconds(seconds))).IsEqualTo(expected);
}
