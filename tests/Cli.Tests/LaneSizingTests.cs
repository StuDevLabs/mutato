using Mutato.Cli;

namespace Cli.Tests;

public class LaneSizingTests
{
    private const long Gb = 1L << 30;

    private static int Target(double cpuS, double wallS, int logical = 16, int? physical = 8) =>
        LaneSizing.CpuTarget(8, physical, logical, TimeSpan.FromSeconds(cpuS), TimeSpan.FromSeconds(wallS));

    [Test]
    [Arguments(9.6, 20.6, 16)] // a light coverage pass: 8 / 0.47 = 17, capped at 2 per core
    [Arguments(10.0, 20.0, 16)] // half busy: twice the cores
    [Arguments(13.0, 20.0, 12)] // 8 / 0.65 = 12.3
    [Arguments(20.0, 20.0, 8)] // busy: physical cores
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

    /// <summary>A container given 4 of a 64-core machine's CPUs starts at 3 lanes. A suite keeping 4 cores
    /// busy is CPU-bound there, so it keeps 3, rather than scaling from the machine's 64 cores.</summary>
    [Test]
    public async Task A_busy_suite_keeps_its_count_where_few_of_many_cores_are_available()
    {
        var target = LaneSizing.CpuTarget(3, 64, 4, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(10));
        await Assert.That(target).IsEqualTo(3);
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
        // Lanes near 0.45 GB, cold runs (the whole suite) up to 1.7 GB, 8 of them unchecked.
        const long lane = 450L << 20, cold = 1700L << 20;
        await Assert.That(LaneSizing.Fits(16, lane, 8, cold, (long)(0.8 * 27 * Gb))).IsTrue();
        await Assert.That(LaneSizing.Fits(17, lane, 8, cold, (long)(0.8 * 24 * Gb))).IsFalse();
        await Assert.That(LaneSizing.Fits(9, lane, 8, cold, (long)(0.8 * 16 * Gb))).IsFalse();
    }

    /// <summary>Cold admission can let in more than the unchecked runs while fewer lanes run, and those stay
    /// alive as lanes grow, so growth makes room for as many as are running.</summary>
    [Test]
    public async Task Growth_makes_room_for_every_cold_run_running_not_only_the_unchecked_ones()
    {
        var live = 3;
        var growth = new LaneGrowth(16, 8, 20 * Gb, () => live);
        await Assert.That(growth.ColdRuns).IsEqualTo(8);
        live = 11;
        await Assert.That(growth.ColdRuns).IsEqualTo(11);
        await Assert.That(new LaneGrowth(16, 8, 20 * Gb).ColdRuns).IsEqualTo(8);
    }

    [Test]
    public async Task Memory_never_fits_before_anything_was_measured()
    {
        await Assert.That(LaneSizing.Fits(9, 0, 8, Gb, 100 * Gb)).IsFalse();
        await Assert.That(LaneSizing.Fits(9, Gb, 8, 0, 100 * Gb)).IsFalse();
    }

    [Test]
    public async Task Initial_lanes_starts_at_target_when_pre_sweep_sizes_fit_the_budget()
    {
        const long worker = 150L << 20;
        const long own = 100L << 20;
        // 4 warm + 2 cold at 150 MB plus 100 MB own = 1 GB << 12.8 GB budget: start straight at 4.
        await Assert.That(LaneSizing.InitialLanes(2, 4, worker, 2, worker, own, (long)(0.8 * 16 * Gb))).IsEqualTo(4);
        // 16 warm + 8 cold at 150 MB plus 100 MB own = 3.7 GB << 21.6 GB budget: start straight at 16.
        await Assert.That(LaneSizing.InitialLanes(8, 16, worker, 8, worker, own, (long)(0.8 * 27 * Gb))).IsEqualTo(16);
    }

    [Test]
    public async Task Initial_lanes_stops_where_conservative_sizes_fill_the_budget_and_never_drops_below_base()
    {
        const long worker = 1L << 30;
        const long own = 512L << 20;
        // Budget 15 GB - 0.5 GB own = 14.5 GB; 4 cold = 4 GB -> room for 10 warm lanes of 16 upfront.
        await Assert.That(LaneSizing.InitialLanes(4, 16, worker, 4, worker, own, 15 * Gb)).IsEqualTo(10);
        // Counting a live overlapped recheck worker (+1 cold) lowers upfront lanes to stay within the same budget.
        await Assert.That(LaneSizing.InitialLanes(4, 16, worker, 5, worker, own, 15 * Gb)).IsEqualTo(9);
        // Tight budget: never below baseLanes.
        await Assert.That(LaneSizing.InitialLanes(8, 16, 2 * Gb, 8, 2 * Gb, own, 12 * Gb)).IsEqualTo(8);
        // Unknown sizes: stay at baseLanes until the sweep measures lanes.
        await Assert.That(LaneSizing.InitialLanes(2, 4, 0, 2, worker, own, 16 * Gb)).IsEqualTo(2);
        await Assert.That(LaneSizing.InitialLanes(2, 4, worker, 2, 0, own, 16 * Gb)).IsEqualTo(2);
    }

    [Test]
    public async Task Cold_admission_reserves_room_for_planned_initial_lanes_beyond_base_workers()
    {
        const long worker = 150L << 20;
        var plan = MemoryPlan.Size(2, false, 16 * Gb, 100L << 20, worker, null);
        var started = 0;
        var gate = ColdAdmission.ForMachine(new ProcessCpuMeter(TimeProvider.System), plan.Lanes, plan,
            () => new(started, 0), plannedLanes: 4);

        await Assert.That(gate.UnstartedLanes).IsEqualTo(4);
        started = 3;
        await Assert.That(gate.UnstartedLanes).IsEqualTo(1);
        started = 4;
        await Assert.That(gate.UnstartedLanes).IsEqualTo(0);

        await Assert.That(plan.LaneCeilingFor(4)).IsLessThan(plan.LaneCeilingFor(2));
        await Assert.That(plan.LaneCeilingFor(4)).IsGreaterThanOrEqualTo(plan.ColdBytes);
    }

    [Test]
    [Arguments(4.0, 10.0, false)] // 0.4 busy cores: wait-bound, recheck shares CPU headroom
    [Arguments(4.9, 10.0, false)] // just under 0.5 busy cores
    [Arguments(5.0, 10.0, true)] // 0.5 busy cores: reserve a lane
    [Arguments(8.0, 10.0, true)] // CPU-busy suite: reserve a lane
    public async Task Recheck_does_not_reserve_a_lane_when_a_wait_bound_suite_scaled_above_base_lanes(
        double cpuS, double wallS, bool expected)
    {
        var reserve = LaneSizing.ReserveLaneForRecheck(
            recheckPending: true, startLanes: 16, baseLanes: 8, workersSet: false,
            TimeSpan.FromSeconds(cpuS), TimeSpan.FromSeconds(wallS));
        await Assert.That(reserve).IsEqualTo(expected);
    }

    [Test]
    public async Task Recheck_keeps_its_reserved_lane_when_workers_are_pinned_unscaled_or_unmeasured()
    {
        var lightCpu = TimeSpan.FromSeconds(2);
        var wall = TimeSpan.FromSeconds(10);

        // Explicit -w: respect the user's cap by reserving a lane for the overlapped recheck.
        await Assert.That(LaneSizing.ReserveLaneForRecheck(true, 16, 8, workersSet: true, lightCpu, wall)).IsTrue();
        // Unscaled suite: keep the reservation.
        await Assert.That(LaneSizing.ReserveLaneForRecheck(true, 8, 8, workersSet: false, lightCpu, wall)).IsTrue();
        // Missing CPU or wall reading: keep the reservation.
        await Assert.That(LaneSizing.ReserveLaneForRecheck(true, 16, 8, workersSet: false, TimeSpan.Zero, wall))
            .IsTrue();
        await Assert.That(LaneSizing.ReserveLaneForRecheck(true, 16, 8, workersSet: false, lightCpu, TimeSpan.Zero))
            .IsTrue();
        // No pending recheck, or only one lane: nothing to reserve.
        await Assert.That(LaneSizing.ReserveLaneForRecheck(false, 16, 8, workersSet: false, wall, wall)).IsFalse();
        await Assert.That(LaneSizing.ReserveLaneForRecheck(true, 1, 1, workersSet: false, wall, wall)).IsFalse();
    }
}
