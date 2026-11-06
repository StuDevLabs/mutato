using Mutato.Cli;

namespace Cli.Tests;

public class LaneSizingTests
{
    private const long Gb = 1L << 30;

    private static int Target(double cpuS, double wallS, int logical = 16, int? physical = 8) =>
        LaneSizing.CpuTarget(8, physical, logical, TimeSpan.FromSeconds(cpuS), TimeSpan.FromSeconds(wallS));

    [Test]
    [Arguments(9.6, 20.6, 16)] // Kevlar's coverage pass: 8 / 0.47 = 17, capped at 2 per core
    [Arguments(10.0, 20.0, 16)] // half busy: twice the cores
    [Arguments(13.0, 20.0, 12)] // 8 / 0.65 = 12.3
    [Arguments(20.0, 20.0, 8)] // busy: physical cores, as before
    [Arguments(40.0, 10.0, 8)] // tests side by side: never fewer than before
    public async Task Lanes_follow_the_share_of_the_wall_spent_on_cpu(double cpuS, double wallS, int expected)
    {
        await Assert.That(Target(cpuS, wallS)).IsEqualTo(expected);
    }

    [Test]
    public async Task Logical_cpus_cap_it()
    {
        await Assert.That(Target(5, 20, logical: 12)).IsEqualTo(12);
    }

    [Test]
    public async Task Nothing_changes_without_a_reading()
    {
        await Assert.That(Target(5, 20, physical: null)).IsEqualTo(8); // Windows: no core count yet
        await Assert.That(Target(0, 20)).IsEqualTo(8);
        await Assert.That(Target(5, 0)).IsEqualTo(8);
    }

    [Test]
    public async Task Memory_counts_each_lane_and_each_unchecked_cold_run_at_the_largest_of_its_kind()
    {
        // Kevlar: lanes near 0.45 GB, cold runs (the whole suite) up to 1.7 GB, 8 of them unchecked.
        const long lane = 450L << 20, cold = 1700L << 20;
        await Assert.That(LaneSizing.Fits(16, lane, 8, cold, (long)(0.8 * 27 * Gb))).IsTrue();
        await Assert.That(LaneSizing.Fits(17, lane, 8, cold, (long)(0.8 * 24 * Gb))).IsFalse();
        await Assert.That(LaneSizing.Fits(9, lane, 8, cold, (long)(0.8 * 16 * Gb))).IsFalse();
    }

    [Test]
    public async Task Memory_never_fits_before_anything_was_measured()
    {
        await Assert.That(LaneSizing.Fits(9, 0, 8, Gb, 100 * Gb)).IsFalse();
        await Assert.That(LaneSizing.Fits(9, Gb, 8, 0, 100 * Gb)).IsFalse();
    }
}
