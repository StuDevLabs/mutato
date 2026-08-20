using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The per-worker drift watch (#297, retuned to a trend by #333), the map's criterion-4 guard.
/// The invariants pinned here are the ones that decide whether it is worth having: it must fire
/// on the shape #259 measured (the same tests costing steadily MORE in a reused worker), it must
/// NOT fire on the noise a healthy run is full of (one slow mutant, GC jitter, an un-baselined
/// mutant) nor on a flat multiplier however high it sits, and the burst rule must be able to
/// tell a hanging MUTANT from a sick WORKER. It never returns a budget — nothing here can
/// lengthen any mutant's clock.
/// </summary>
public class DriftDetectorTests
{
    [Test]
    public async Task Steady_rerun_drift_fires_once_the_window_is_full()
    {
        // Giraffe's signature: predicted 500ms, each rerun ~130ms slower than the last.
        // Band = 500 + 0.10×500 = 550ms, so each rep adds 130/550 = 0.236 bands and the two
        // half-medians land 5 reps apart — a rise of 1.18 bands, over the threshold.
        // Rep 1 is the worker's cold opening run and is not scored, so the window closes on
        // rep 11 rather than rep 10.
        var d = new DriftDetector();
        bool fired = false;
        for (int rep = 1; rep <= 11; rep++)
        {
            fired = d.Completed(elapsedMs: 500 + 130 * rep, predictedMs: 500);
            // Ten observations cannot fire whatever they say — the window is the whole point.
            if (rep < 11)
            {
                await Assert.That(fired).IsFalse().Because($"fired at rep {rep}, before the window was full");
            }
        }

        await Assert.That(fired).IsTrue();
    }

    [Test]
    public async Task A_flat_series_never_fires_however_far_over_the_band_it_sits()
    {
        // THE ASSERTION THIS WHOLE CHANGE EXISTS FOR (#333). Contention is a constant multiplier
        // on every rerun — measured at a flat 2.0× across 428 Giraffe mutants (#329) — and it
        // belongs to the MACHINE, not to the worker. The level test that shipped first could not
        // tell it from drift, and its remedy is the one #320 established is wrong for it:
        // recycling spends more of the resource that is already short.
        //
        // Every observation here clears the band on its own, which is exactly what the old test
        // fired on...
        await Assert.That(DriftDetector.Score(4_000, 500)).IsGreaterThan(1);

        // ...and the trend reads 0, because a constant cancels under a difference of medians.
        var d = new DriftDetector();
        for (int rep = 0; rep < 40; rep++)
        {
            await Assert.That(d.Completed(elapsedMs: 4_000, predictedMs: 500)).IsFalse()
                .Because($"fired at rep {rep} on a series that never grew");
        }

        // Not an artefact of every observation being identical: a flat 2.0× multiplier over
        // covering sets of wildly different width is still flat. This series is SHUFFLED, which
        // is the easy half of that claim — the ordered half, which the shuffle hides and which
        // the scheduler actually produces, is the test below.
        var mixed = new DriftDetector();
        double[] predictions = [20, 500, 60, 3_000, 120, 40, 900, 75, 1_500, 200];
        for (int rep = 0; rep < 40; rep++)
        {
            double p = predictions[rep % predictions.Length];
            await Assert.That(mixed.Completed(elapsedMs: (long)(2.0 * p), predictedMs: p)).IsFalse()
                .Because($"fired at rep {rep} on a flat 2.0× multiplier");
        }
    }

    [Test]
    public async Task An_ORDERED_window_of_mixed_widths_is_still_a_flat_multiplier()
    {
        // The gap the shuffled series above leaves open (review of PR #338), and the reason the
        // trend is not just a difference of medians. `Score` is NOT flat under a flat multiplier
        // when the predictions differ: it is `overshoot × Leverage(predicted)`, and leverage runs
        // from ~0.04 on a 20ms covering set to 3.75 on a 3s one. So a window ordered by width
        // reads a pure multiplier as growth — these two half-medians are over a band apart with
        // nothing drifting at all.
        await Assert.That(DriftDetector.Score(2 * 900, 900) - DriftDetector.Score(2 * 60, 60))
            .IsGreaterThan(1);

        // It is not a hypothetical order either: the isolation audit's queue is deliberately
        // SPT/ascending (#170) so that it cannot reproduce the first pass's lane composition, so
        // a lane there dequeues exactly this shape, and a floor-tied primary queue can too.
        double[] byWidth = [20, 40, 60, 75, 120, 200, 500, 900, 1_500, 3_000];
        foreach (double m in new[] { 1.5, 2.0, 3.0, 6.0 })
        {
            // Both directions, because the correction must not fire one either: under LPT the
            // widths DESCEND, and that is the sign an unclamped subtraction would turn into
            // growth. Every rotation of both orders is exercised — 40 reps over a 10-window.
            var up = new DriftDetector();
            var down = new DriftDetector();
            for (int rep = 0; rep < 40; rep++)
            {
                double wide = byWidth[rep % byWidth.Length];
                double narrow = byWidth[^(1 + rep % byWidth.Length)];
                await Assert.That(up.Completed((long)(m * wide), wide)).IsFalse()
                    .Because($"fired at rep {rep} on an ASCENDING window at a flat {m}×");
                await Assert.That(down.Completed((long)(m * narrow), narrow)).IsFalse()
                    .Because($"fired at rep {rep} on a DESCENDING window at a flat {m}×");
            }
        }

        // What the correction must NOT cost: the same widths with a real rise on top still fire.
        // 250ms/rep against predictions that never exceed the 500ms absolute allowance — the fast
        // suites #259 was found on, where a ratio is dominated by fixed dispatch and prices no
        // multiplier at all.
        var drifting = new DriftDetector();
        bool fired = false;
        for (int rep = 1; rep <= 11; rep++)
        {
            double p = byWidth[rep % 6];   // 40, 60, 75, 120, 20, 40 …
            fired = drifting.Completed((long)(2 * p) + 250 * rep, p);
        }

        await Assert.That(fired).IsTrue()
            .Because("a rise this steep is drift whatever the widths under it were doing");
    }

    [Test]
    public async Task A_workers_cold_opening_run_teaches_the_window_nothing()
    {
        // #329 measured a freshly-spawned lane's opening RUN at 3.26× steady state on the widest
        // covering set and 19× on a narrow one, and LPT hands that slot to the widest mutant in
        // the catalogue. It is a measurement of process startup, not of the thing being watched —
        // the same argument as the null-baseline skip — so it is excluded.
        //
        // The MAGNITUDE is smaller than the decision argued, and it is written down here rather
        // than inherited: #333 expected a scored cold run to inflate the first half and SUPPRESS
        // a real rise, but the median is outlier-immune — an 18-band opening observation moves
        // the oldest half's median by exactly one RANK, and it has rolled out of a 10-window by
        // the run after the one where it could matter. What the exclusion actually buys is that
        // the window spans ten REAL reps instead of nine, and that the one observation guaranteed
        // to be unrepresentative is not one of the ten. A slot, not an immunity.
        //
        // Its direction is the safety property: the excluded run is always the OLDEST, so
        // scoring it could only ever lower the trend. A cold opening run cannot fabricate one.
        var d = new DriftDetector();
        await Assert.That(d.Completed(elapsedMs: 10_000, predictedMs: 500)).IsFalse();
        bool fired = false;
        for (int rep = 1; rep <= 10; rep++)
        {
            fired = d.Completed(elapsedMs: 500 + 130 * rep, predictedMs: 500);
            // Exactly ONE run is excused, so the window closes on the 11th run of the worker's
            // life — not the 10th, and not never.
            if (rep < 10)
            {
                await Assert.That(fired).IsFalse().Because($"fired {rep + 1} runs in, before the window was full");
            }
        }

        await Assert.That(fired).IsTrue();

        // An unmeasurable opening run spends the excuse too: whichever run went first is the one
        // that paid the startup cost, whether or not its cost was comparable to a prediction.
        var underRan = new DriftDetector();
        underRan.CompletedUnmeasurable();
        fired = false;
        for (int rep = 1; rep <= 10; rep++)
        {
            fired = underRan.Completed(elapsedMs: 500 + 130 * rep, predictedMs: 500);
        }

        await Assert.That(fired).IsTrue();
    }

    [Test]
    public async Task The_sensitivity_floor_is_a_property_of_the_window()
    {
        // Half-vs-half puts the two medians W/2 = 5 reps apart, so a rise of d bands/rep reads
        // 5d and clears the threshold only above 0.2 bands/rep — ~100ms/rep against a 500ms
        // band. Recorded as a test rather than only a comment because it is the known cost of
        // this window, and the number a future re-tuning has to argue against.
        //
        // #259's own 150ms/rep clears it by 1.5×.
        var fast = new DriftDetector();
        bool fired = false;
        for (int rep = 1; rep <= 11; rep++)
        {
            fired = fast.Completed(elapsedMs: 20 + 150 * rep, predictedMs: 20);
        }

        await Assert.That(fired).IsTrue();

        // A hypothetical 30ms/rep leak does not, and accumulates ~1200ms over a 40-rerun lane:
        // under the 1500ms budget floor, but not comfortably under a tight budget. Named, not
        // hidden — this is the band the watch is blind in.
        var slow = new DriftDetector();
        for (int rep = 1; rep <= 40; rep++)
        {
            await Assert.That(slow.Completed(elapsedMs: 20 + 30 * rep, predictedMs: 20)).IsFalse();
        }
    }

    [Test]
    public async Task A_healthy_worker_never_fires()
    {
        // Ordinary jitter on a fast suite: 20ms predicted, up to 200ms actual. Well inside the
        // 500ms absolute allowance, which is exactly what that allowance is for.
        var d = new DriftDetector();
        for (int rep = 0; rep < 50; rep++)
        {
            await Assert.That(d.Completed(elapsedMs: 20 + rep % 9 * 20, predictedMs: 20)).IsFalse();
        }
    }

    [Test]
    public async Task A_slow_suite_gets_relative_headroom()
    {
        // 10s suite, every rerun a full second over: band = 500 + 1000 = 1500ms, so +1s scores
        // 0.67 and never fires. On a 20ms suite the same absolute second would score 2.0 — that
        // asymmetry is the entire reason the band is absolute+relative and not one or the other.
        var d = new DriftDetector();
        for (int rep = 0; rep < 30; rep++)
        {
            await Assert.That(d.Completed(elapsedMs: 11_000, predictedMs: 10_000)).IsFalse();
        }

        await Assert.That(DriftDetector.Score(11_000, 10_000)).IsLessThan(1);
        await Assert.That(DriftDetector.Score(1_020, 20)).IsGreaterThan(1);
    }

    [Test]
    public async Task One_legitimately_slower_mutant_cannot_fire_it()
    {
        // The median is what makes this a SUSTAINED-shift detector: a mutated path that takes a
        // pathological-but-honest 5s inside a 500ms budget is a single outlier, and a run is
        // full of those. Nine healthy reps plus that one must stay quiet.
        var d = new DriftDetector();
        bool fired = false;
        for (int rep = 0; rep < 9; rep++)
        {
            fired |= d.Completed(elapsedMs: 520, predictedMs: 500);
        }

        fired |= d.Completed(elapsedMs: 5_000, predictedMs: 500);
        await Assert.That(fired).IsFalse();
    }

    [Test]
    public async Task An_unbaselined_mutant_is_not_a_measurement()
    {
        // The coverage pass measured nothing for this mutant's covering set, so there is nothing
        // to compare against. Scoring it anyway would read "unknown" as "slow" and recycle a
        // healthy worker every ten mutants.
        var d = new DriftDetector();
        for (int rep = 0; rep < 30; rep++)
        {
            await Assert.That(d.Completed(elapsedMs: 9_000, predictedMs: null)).IsFalse();
        }
    }

    [Test]
    public async Task A_measured_zero_baseline_is_still_a_measurement()
    {
        // Baselines are serialised to one decimal, so a test faster than 0.05ms reads back as
        // 0.0 — present and measured, not missing. Folding that into "no baseline" would leave
        // every instant-test target permanently unwatched, and a zero prediction is precisely
        // where the band's absolute half gives pure-excess sensitivity. The series has to GROW
        // to demonstrate that (a fixed 2s at a zero prediction is a level, and levels no longer
        // fire whatever their height) — 130ms/rep at a 500ms band is 0.26 bands/rep, above the
        // 0.2 floor.
        var d = new DriftDetector();
        bool fired = false;
        for (int rep = 1; rep <= 11; rep++)
        {
            fired = d.Completed(elapsedMs: 130 * rep, predictedMs: 0);
        }

        await Assert.That(fired).IsTrue();

        // ...and it is the same band, so an instant test that stays instant stays quiet.
        var healthy = new DriftDetector();
        for (int rep = 0; rep < 30; rep++)
        {
            await Assert.That(healthy.Completed(elapsedMs: 15, predictedMs: 0)).IsFalse();
        }
    }

    [Test]
    public async Task A_cold_lanes_opening_run_reads_over_the_band_and_that_decides_nothing()
    {
        // CHARACTERISATION of `Score`, not an invariant — re-pointed by #329 at what it actually
        // measures, and re-named by #333 because the property it pins no longer decides
        // anything. `Score` survives unchanged as the per-observation quantity, but it is a
        // LEVEL, and the watch now fires on the GROWTH in it: everything below reads over or
        // under the band without any of it being a fire decision. The old name asserted "a
        // healthy wide mutant scores over the band", which the control refuted: what scores over
        // the band is a COLD LANE'S OPENING RUN UNDER CONTENTION, and width is only how it got
        // picked. So the pin is a PAIR — the same mutant, the same prediction, read at 11 lanes
        // and at `--workers 1`.
        const double predicted = 569 + 287 * 0.44;   // Σ baselines + the shipped dispatch term

        // 11 lanes: Giraffe's widest mutant (287 covering tests, 569ms of baselines) records
        // ~1394ms and scores ~1.23. Not width being under-predicted — `212ms steady × 3.26
        // (first RUN in a freshly-spawned lane) × 2.00 (11 lanes on 12 cores)`. The steady 212
        // is the part that scales with n, and it is the part `predicted` above already carries;
        // the two multipliers on top of it are not per-test costs at all. LPT orders the queue
        // by descending budget, so the widest covering sets are dequeued first and land in the
        // coldest workers on the machine.
        await Assert.That(DriftDetector.Score(1394, predicted)).IsBetween(1.15, 1.30);

        // 1 lane, steady state: the same mutant costs 212ms and is nowhere near the band. This
        // is the reading a healthy wide mutant actually gets, and across the whole 449-mutant
        // run at `--workers 1` nothing clears the band at all.
        await Assert.That(DriftDetector.Score(212, predicted)).IsLessThan(-0.7);

        // Width cannot explain a spread it is CONSTANT across: twelve mutants, all 287 covering
        // tests, one prediction, spanning over the band down to below −0.7 in one 11-lane run.
        // Position is one reason (eleven of the twelve are their lane's opening run); the other
        // is that a Killed mutant bails at first failure, so it never pays for the whole set —
        // 91–998ms across the Killed against 962–1381ms across the Survived.
        long[] elapsedAt11Lanes = [1381, 1323, 1300, 1286, 1285, 998, 962, 858, 646, 445, 347, 270];
        await Assert.That(DriftDetector.Score(elapsedAt11Lanes.Max(), predicted)).IsGreaterThan(1);
        await Assert.That(DriftDetector.Score(elapsedAt11Lanes.Min(), predicted)).IsLessThan(-0.7);

        // The pre-#326 arithmetic on the same reading, kept because it is what #320 acted on:
        // with no dispatch term at all the score read (1394−569)/557 = 1.48.
        await Assert.That(DriftDetector.Score(1394, 569)).IsBetween(1.4, 1.5);

        // What kept the 1.23 from being a live false-failure source under the LEVEL test was
        // density, not the score: a window is 10 CONSECUTIVE completed runs, and Giraffe has ~12
        // mutants this wide spread over 11 lanes, so no worker ever saw two in a row.
        var d = new DriftDetector();
        for (int rep = 0; rep < 30; rep++)
        {
            bool wide = rep % 5 == 0;
            await Assert.That(d.Completed(wide ? 1394 : 60, wide ? predicted : 55)).IsFalse();
        }

        // #333's answer removes the dependence on that luck. The case the level test could not
        // survive — a suite where most tests touch most code, so EVERY run in the window sits at
        // the contended reading — is now a flat series and reads a trend of exactly 0.
        var sustained = new DriftDetector();
        for (int rep = 0; rep < 30; rep++)
        {
            await Assert.That(sustained.Completed(1394, predicted)).IsFalse()
                .Because("a whole window at the contended level is contention, not drift");
        }
    }

    [Test]
    public async Task Three_timeouts_on_distinct_mutants_are_a_worker_problem()
    {
        var d = new DriftDetector();
        await Assert.That(d.CoopTimeout(1)).IsFalse();
        await Assert.That(d.CoopTimeout(2)).IsFalse();
        await Assert.That(d.CoopTimeout(3)).IsTrue();
        // The burst is consumed by firing: the next one starts from scratch rather than firing
        // again on every subsequent timeout.
        await Assert.That(d.CoopTimeout(4)).IsFalse();
    }

    [Test]
    public async Task One_mutant_timing_out_repeatedly_is_a_mutant_problem()
    {
        // The DISTINCT qualifier is the whole tell. A single hanging mutant re-run by the
        // passed-count gate, or requeued and landing back in the same lane, must never be read
        // as a sick worker — that would recycle a healthy process on every genuine hang.
        var d = new DriftDetector();
        for (int rep = 0; rep < 10; rep++)
        {
            await Assert.That(d.CoopTimeout(42)).IsFalse();
        }
    }

    [Test]
    public async Task A_completed_run_breaks_a_burst()
    {
        // "Consecutive" means uninterrupted: a worker that finishes work in between is plainly
        // still finishing work, whatever the two timeouts either side of it were.
        var d = new DriftDetector();
        d.CoopTimeout(1);
        d.CoopTimeout(2);
        d.Completed(elapsedMs: 100, predictedMs: 100);
        await Assert.That(d.CoopTimeout(3)).IsFalse();

        // Same for a completed-but-unmeasurable run (the covering set under-ran).
        d.CoopTimeout(4);
        d.CoopTimeout(5);
        d.CompletedUnmeasurable();
        await Assert.That(d.CoopTimeout(6)).IsFalse();
    }
}
