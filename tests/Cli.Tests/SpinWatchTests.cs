using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// #854: which lanes' workers spun the CPU, and whether a mutant ran beside one. DedicatedThreadPool's coverage pass kept
/// 0.16 cores busy; two mutants that stop its idle workers parking kept about four each, and starved the other lanes.
/// </summary>
public class SpinWatchTests
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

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
        await Assert.That(spin.Sample(1, worker, S(10), S(1))).IsNull();
        // One core for half a second: a plain hang on one thread.
        await Assert.That(spin.Sample(1, worker, S(10.5), S(1.5))).IsNull();
        // Four cores for half a second.
        await Assert.That(spin.Sample(1, worker, S(12.5), S(2))).IsEqualTo(4.0);
        // A new worker on the lane starts afresh: its CPU isn't the last one's.
        await Assert.That(spin.Sample(1, new object(), S(0.1), S(2.5))).IsNull();
    }

    [Test]
    public async Task A_mutant_runs_beside_a_spin_only_on_another_lane_and_only_while_it_spun()
    {
        var spin = new SpinWatch(0.16);
        var worker = new object();
        spin.Sample(2, worker, S(0), S(24));
        spin.Sample(2, worker, S(2), S(24.5));
        // Lane 2 spun from 24 s to 24.5 s.
        await Assert.That(spin.BesideSpin(4, S(24.2), S(29))).IsTrue();
        await Assert.That(spin.BesideSpin(4, S(20), S(24.1))).IsTrue();
        await Assert.That(spin.BesideSpin(4, S(25), S(29))).IsFalse();
        await Assert.That(spin.BesideSpin(4, S(10), S(24))).IsFalse();
        // Its own spin is the mutant's doing.
        await Assert.That(spin.BesideSpin(2, S(24), S(29))).IsFalse();
    }
}
