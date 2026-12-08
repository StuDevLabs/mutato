using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// #854: which lanes' workers spun the CPU, and whether a mutant ran beside one. DedicatedThreadPool's coverage pass kept
/// 0.16 cores busy; two mutants that stop its idle workers parking kept about four each, and starved the other lanes.
/// </summary>
public class SpinWatchTests
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    // DedicatedThreadPool's spinners ran their own code 0.4-20 M times a second.
    private static MutantTicks Hot(int mutant) => new(mutant, 2_000_000);

    [Test]
    public async Task A_worker_spins_past_four_times_the_suites_share_and_never_under_two_cores()
    {
        await Assert.That(new SpinWatch(0.16).ThresholdCores).IsEqualTo(SpinWatch.MinCores);
        await Assert.That(new SpinWatch(0).ThresholdCores).IsEqualTo(SpinWatch.MinCores);
        // A suite that keeps two cores busy by itself spins at eight.
        await Assert.That(new SpinWatch(2).ThresholdCores).IsEqualTo(8.0);
    }

    [Test]
    public async Task A_sample_spins_on_the_cores_used_since_the_lanes_last()
    {
        var spin = new SpinWatch(0.16);
        var worker = new object();
        // The first sample of a worker only starts the count.
        await Assert.That(spin.Sample(1, worker, S(10), S(1), Hot(7))).IsNull();
        // One core for half a second: a plain hang on one thread.
        await Assert.That(spin.Sample(1, worker, S(10.5), S(1.5), Hot(7))).IsNull();
        // Four cores for half a second, the mutant's code running fast in this sample and the one before.
        await Assert.That(spin.Sample(1, worker, S(12.5), S(2), Hot(7))).IsEqualTo(4.0);
        // A new worker on the lane starts afresh: its CPU isn't the last one's.
        await Assert.That(spin.Sample(1, new object(), S(0.1), S(2.5), Hot(7))).IsNull();
    }

    [Test]
    public async Task A_lane_busy_with_the_suites_own_threads_is_no_spin()
    {
        // The stack-signals spike: Polly's lane at 2.3 cores and Kevlar's at 2.0-4.8 ran their mutant's code at most
        // 205 k times a second; DedicatedThreadPool's spinners ran it 0.4-20 M times a second in every sample.
        var spin = new SpinWatch(0.16);
        var worker = new object();
        spin.Sample(1, worker, S(0), S(1), new MutantTicks(7, 34_000));
        await Assert.That(spin.Sample(1, worker, S(2), S(1.5), new MutantTicks(7, 34_000))).IsNull();
        // No reading of the mutant's code at all (a host between runs, or a worker that hasn't said).
        await Assert.That(spin.Sample(1, worker, S(4), S(2), null)).IsNull();
        await Assert.That(spin.BesideSpin(2, S(0), S(3))).IsFalse();
    }

    [Test]
    public async Task The_mutants_code_runs_fast_two_samples_in_a_row_before_a_lane_spins()
    {
        var spin = new SpinWatch(0.16);
        var worker = new object();
        spin.Sample(1, worker, S(0), S(1), null);
        // One fast half-second, as Polly's mutant #241 started: no spin.
        await Assert.That(spin.Sample(1, worker, S(2), S(1.5), Hot(241))).IsNull();
        await Assert.That(spin.Sample(1, worker, S(4), S(2), new MutantTicks(241, 200))).IsNull();
        // Fast in two samples, but of two mutants: each only once.
        await Assert.That(spin.Sample(1, worker, S(6), S(2.5), Hot(241))).IsNull();
        await Assert.That(spin.Sample(1, worker, S(8), S(3), Hot(242))).IsNull();
        // The same mutant fast again: two in a row.
        await Assert.That(spin.Sample(1, worker, S(10), S(3.5), Hot(242))).IsEqualTo(4.0);
        await Assert.That(spin.BesideSpin(2, S(3.2), S(4))).IsTrue();
        await Assert.That(spin.BesideSpin(2, S(0), S(2.9))).IsFalse();
    }

    [Test]
    public async Task A_mutant_runs_beside_a_spin_only_on_another_lane_and_only_while_it_spun()
    {
        var spin = new SpinWatch(0.16);
        var worker = new object();
        spin.Sample(2, worker, S(0), S(24), Hot(92));
        spin.Sample(2, worker, S(2), S(24.5), Hot(92));
        // Lane 2 spun from 24 s to 24.5 s.
        await Assert.That(spin.BesideSpin(4, S(24.2), S(29))).IsTrue();
        await Assert.That(spin.BesideSpin(4, S(20), S(24.1))).IsTrue();
        await Assert.That(spin.BesideSpin(4, S(25), S(29))).IsFalse();
        await Assert.That(spin.BesideSpin(4, S(10), S(24))).IsFalse();
        // Its own spin is the mutant's doing.
        await Assert.That(spin.BesideSpin(2, S(24), S(29))).IsFalse();
    }
}
