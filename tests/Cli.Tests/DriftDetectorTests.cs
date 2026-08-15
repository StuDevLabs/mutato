using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The per-worker drift watch (#297), the map's criterion-4 guard. The invariants pinned here
/// are the ones that decide whether it is worth having: it must fire on the shape #259
/// measured (the same tests costing steadily more in a reused worker), it must NOT fire on the
/// noise a healthy run is full of (one slow mutant, GC jitter, an un-baselined mutant), and the
/// burst rule must be able to tell a hanging MUTANT from a sick WORKER. It never returns a
/// budget — nothing here can lengthen any mutant's clock.
/// </summary>
public class DriftDetectorTests
{
    [Test]
    public async Task Steady_rerun_drift_fires_once_the_window_is_full()
    {
        // Giraffe's signature: predicted 500ms, each rerun ~130ms slower than the last.
        // Band = 500 + 0.10×500 = 550ms, so rep 5 (+650ms) is already over it.
        var d = new DriftDetector();
        bool fired = false;
        for (int rep = 1; rep <= 10; rep++)
        {
            fired = d.Completed(elapsedMs: 500 + 130 * rep, predictedMs: 500);
            // Nine observations cannot fire whatever they say — the window is the whole point.
            if (rep < 10)
            {
                await Assert.That(fired).IsFalse().Because($"fired at rep {rep}, before the window was full");
            }
        }

        await Assert.That(fired).IsTrue();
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
        // where the band's absolute half gives pure-excess sensitivity.
        var d = new DriftDetector();
        bool fired = false;
        for (int rep = 0; rep < 10; rep++)
        {
            fired = d.Completed(elapsedMs: 2_000, predictedMs: 0);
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
    public async Task Three_timeouts_on_distinct_mutants_are_a_worker_problem()
    {
        var d = new DriftDetector();
        await Assert.That(d.CoopTimeout(1)).IsNull();
        await Assert.That(d.CoopTimeout(2)).IsNull();
        var burst = d.CoopTimeout(3);
        await Assert.That(burst).IsNotNull();
        await Assert.That(burst!).IsEquivalentTo(new[] { 1, 2, 3 });
        // The burst is consumed by firing: the next one starts from scratch rather than firing
        // again on every subsequent timeout.
        await Assert.That(d.CoopTimeout(4)).IsNull();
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
            await Assert.That(d.CoopTimeout(42)).IsNull();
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
        await Assert.That(d.CoopTimeout(3)).IsNull();

        // Same for a completed-but-unmeasurable run (the covering set under-ran).
        d.CoopTimeout(4);
        d.CoopTimeout(5);
        d.CompletedUnmeasurable();
        await Assert.That(d.CoopTimeout(6)).IsNull();
    }
}
