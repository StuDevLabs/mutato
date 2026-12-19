using Mutato.Cli;

namespace Cli.Tests;

/// <summary>How the run sizes its processes' memory: the limit it reads, the lanes a heavy test class leaves
/// room for, and what cold admission projects.</summary>
public class MemoryAdmissionTests
{
    private static readonly TimeSpan Pause = ColdAdmission.DefaultInterval;

    private const long Mb = 1L << 20;
    private const long Gb = 1L << 30;

    // ---- the limit: a cgroup's, walked up from this process's own -------------------------------------------------

    private static long Limit(string? cgroup, Dictionary<string, string> files, string? mountinfo = null,
        long physical = 32 * Gb, long fallback = 99 * Gb) =>
        MemoryLimit.Read(cgroup, mountinfo, path => files.GetValueOrDefault(path), physical, fallback);

    private const string JobUnit = "0::/user.slice/user@1000.service/app.slice/job-x.service\n";
    private const string JobDir = "/sys/fs/cgroup/user.slice/user@1000.service/app.slice/job-x.service";

    public static IEnumerable<Func<(string Case, string? Cgroup, Dictionary<string, string> Files, long Expected)>> Cgroups()
    {
        // `job run --mem 14G`: the unit's own memory.max.
        yield return () => ("unit's own max", JobUnit,
            new() { [JobDir + "/memory.max"] = "15032385536\n", [JobDir + "/memory.high"] = "max\n" }, 14 * Gb);
        // An agent session: no limit on its own scope, 24 GB on a slice above it.
        yield return () => ("an ancestor's max", JobUnit,
            new()
            {
                [JobDir + "/memory.max"] = "max\n",
                ["/sys/fs/cgroup/user.slice/user@1000.service/memory.max"] = "25769803776\n",
            }, 24 * Gb);
        // Past memory.high the kernel throttles, which reads as slow tests and false hangs.
        yield return () => ("memory.high below max", JobUnit,
            new() { [JobDir + "/memory.max"] = "17179869184", [JobDir + "/memory.high"] = "12884901888" }, 12 * Gb);
        // A container mounts its own cgroup at the root and sees "0::/".
        yield return () => ("container root", "0::/\n", new() { ["/sys/fs/cgroup/memory.max"] = "8589934592" }, 8 * Gb);
        yield return () => ("cgroup v1", "12:memory:/docker/abc\n5:cpu,cpuacct:/docker/abc\n",
            new() { ["/sys/fs/cgroup/memory/docker/abc/memory.limit_in_bytes"] = "7516192768" }, 7 * Gb);
        yield return () => ("cgroup v1 unlimited", "12:memory:/\n",
            new() { ["/sys/fs/cgroup/memory/memory.limit_in_bytes"] = "9223372036854771712" }, 99 * Gb);
        yield return () => ("no limit anywhere", JobUnit, new() { [JobDir + "/memory.max"] = "max" }, 99 * Gb);
        yield return () => ("a limit above the machine's memory", "0::/\n",
            new() { ["/sys/fs/cgroup/memory.max"] = "68719476736" }, 32 * Gb);
        yield return () => ("not Linux", null, new(), 99 * Gb);
    }

    [Test]
    [MethodDataSource(nameof(Cgroups))]
    public async Task The_limit_is_the_tightest_cgroup_limit_over_the_process(string @case, string? cgroup,
        Dictionary<string, string> files, long expected)
    {
        await Assert.That(Limit(cgroup, files)).IsEqualTo(expected);
    }

    // The host's usual mounts: the unified hierarchy at /sys/fs/cgroup with the root cgroup as its root.
    private const string HostMounts =
        "26 1 0:22 / /sys/fs/cgroup rw,nosuid,nodev,noexec,relatime shared:4 - cgroup2 cgroup2 rw,nsdelegate\n"
        + "1 0 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw\n";

    // A container without its own cgroup namespace: /proc/self/cgroup names the host path, and the mount shows that
    // cgroup as its root.
    private const string DockerMounts =
        "800 790 0:30 /docker/abc /sys/fs/cgroup ro,nosuid,nodev,noexec,relatime - cgroup2 cgroup rw\n";

    private const string DockerV1Mounts =
        "810 790 0:31 /docker/abc /sys/fs/cgroup/memory ro,nosuid - cgroup cgroup rw,memory\n"
        + "811 790 0:32 /docker/abc /sys/fs/cgroup/cpu,cpuacct ro,nosuid - cgroup cgroup rw,cpu,cpuacct\n";

    public static IEnumerable<Func<(string Case, string Cgroup, string Mountinfo, Dictionary<string, string> Files, long Expected)>> Mounts()
    {
        // `job`: a systemd unit on the host, whose mount root is "/": the path maps as it reads.
        yield return () => ("systemd unit on the host", JobUnit, HostMounts,
            new() { [JobDir + "/memory.max"] = "15032385536" }, 14 * Gb);
        // The container's own cgroup is the mount's root, so a child of it is right under the mount point.
        yield return () => ("child of a container's root", "0::/docker/abc/child\n", DockerMounts,
            new()
            {
                ["/sys/fs/cgroup/memory.max"] = "15032385536",
                ["/sys/fs/cgroup/child/memory.max"] = "6442450944",
            }, 6 * Gb);
        yield return () => ("the container's own cgroup", "0::/docker/abc\n", DockerMounts,
            new() { ["/sys/fs/cgroup/memory.max"] = "15032385536" }, 14 * Gb);
        yield return () => ("v1 child of a container's root", "9:memory:/docker/abc/child\n4:cpu,cpuacct:/docker/abc\n",
            DockerV1Mounts,
            new()
            {
                ["/sys/fs/cgroup/memory/memory.limit_in_bytes"] = "15032385536",
                ["/sys/fs/cgroup/memory/child/memory.limit_in_bytes"] = "6442450944",
            }, 6 * Gb);
        // Mounted somewhere else than /sys/fs/cgroup, with a space in the path.
        yield return () => ("mounted elsewhere", "0::/ci/runner\n",
            "40 1 0:40 / /run/my\\040cgroup rw - cgroup2 cgroup2 rw\n",
            new() { ["/run/my cgroup/ci/runner/memory.max"] = "8589934592" }, 8 * Gb);
        // A path outside the mount's root (another namespace's): read as it is, walking up to the mount.
        yield return () => ("path outside the mount root", "0::/elsewhere/x\n", DockerMounts,
            new() { ["/sys/fs/cgroup/memory.max"] = "8589934592" }, 8 * Gb);
    }

    [Test]
    [MethodDataSource(nameof(Mounts))]
    public async Task The_cgroup_path_maps_through_the_mount_s_root(string @case, string cgroup, string mountinfo,
        Dictionary<string, string> files, long expected)
    {
        await Assert.That(Limit(cgroup, files, mountinfo)).IsEqualTo(expected);
    }

    [Test]
    public async Task Physical_memory_is_read_from_meminfo()
    {
        await Assert.That(MemoryLimit.PhysicalBytes("MemFree:  1 kB\nMemTotal:       29046892 kB\n"))
            .IsEqualTo(29046892L * 1024);
        await Assert.That(MemoryLimit.PhysicalBytes(null)).IsEqualTo(0);
    }

    // ---- the lanes that fit ----------------------------------------------------------------------------------------

    private const string ForLoop = "Fluid.Tests.ForLoopUsageTests";

    private static MemoryPlan Plan(long limit, long passPeak, int workers = 8, bool workersSet = false,
        MemoryRecord? remembered = null, long own = 500 * Mb) =>
        MemoryPlan.Size(workers, workersSet, limit, own, passPeak, remembered);

    private static MemoryRecord Remembered(long laneMb, long coldMb, string heaviest = ForLoop) =>
        new("setup", heaviest, laneMb * Mb, coldMb * Mb, 20_000);

    [Test]
    // A coverage pass that peaks at 0.75 GB, lanes under 0.5 GB. Nothing changes.
    [Arguments("Kevlar on a 16 GB cap", 16, 750, 8, false)]
    [Arguments("Kevlar on the box", 27, 750, 8, false)]
    // A pass that peaks at 1.1 GB: 8 lanes and 8 unchecked cold runs overflow 12 GB.
    [Arguments("NodaTime on a 12 GB cap", 12, 1080, 7, true)]
    [Arguments("NodaTime on a 13 GB cap", 13, 1080, 8, false)]
    // A pass that peaks at 3.5 GB, a test class compiling with Roslyn. 8 lanes overflow 14 GB.
    [Arguments("Fluid on a 14 GB cap", 14, 3500, 2, true)]
    [Arguments("Fluid on the box", 27, 3500, 5, true)]
    [Arguments("Fluid on an 8 GB CI runner", 8, 3500, 1, true)]
    public async Task A_heavy_process_caps_the_lanes_where_its_peak_times_the_lanes_does_not_fit(string @case,
        int limitGb, int peakMb, int lanes, bool heavy)
    {
        var plan = Plan(limitGb * Gb, peakMb * Mb);

        await Assert.That(plan.Lanes).IsEqualTo(lanes);
        await Assert.That(plan.Heavy).IsEqualTo(heavy);
        await Assert.That(plan.WarmFloor).IsEqualTo(heavy ? peakMb * Mb : 0);
    }

    [Test]
    public async Task The_cgroup_limit_sets_the_budget()
    {
        var plan = Plan(14 * Gb, 3500 * Mb);

        await Assert.That(plan.LimitBytes).IsEqualTo(14 * Gb);
        await Assert.That(plan.BudgetBytes).IsEqualTo((long)(0.8 * 14 * Gb));
        // The lanes at a lane's size, beside one cold run and this process, inside the budget; one more is not.
        await Assert.That(plan.OwnBytes + plan.Lanes * plan.LaneBytes + plan.ColdBytes)
            .IsLessThanOrEqualTo(plan.BudgetBytes);
        await Assert.That(plan.OwnBytes + (plan.Lanes + 1) * plan.LaneBytes + plan.ColdBytes)
            .IsGreaterThan(plan.BudgetBytes);
    }

    [Test]
    // 3.5 GB peaks at 14 GB: two lanes share what one cold run leaves of the budget.
    [Arguments(14, 3500, 8, 2, 3734)]
    // A 16 GB cap: far above what the lanes hold, so it never fires.
    [Arguments(16, 750, 8, 8, 1482)]
    // A lane never has to hold less than a whole-suite run.
    [Arguments(8, 3500, 8, 1, 3500)]
    public async Task A_lane_is_replaced_past_its_share_of_the_budget(int limitGb, int peakMb, int workers, int lanes,
        int ceilingMb)
    {
        var plan = Plan(limitGb * Gb, peakMb * Mb, workers);

        await Assert.That(plan.Lanes).IsEqualTo(lanes);
        await Assert.That(plan.LaneCeilingBytes / Mb).IsEqualTo(ceilingMb);
    }

    [Test]
    public async Task Lanes_set_with_w_are_kept_and_counted_at_the_heavy_size()
    {
        var plan = Plan(14 * Gb, 3500 * Mb, workersSet: true);

        await Assert.That(plan.Lanes).IsEqualTo(8);
        await Assert.That(plan.Heavy).IsTrue();
        await Assert.That(plan.WarmFloor).IsEqualTo(3500 * Mb);
    }

    [Test]
    public async Task Sizes_an_earlier_run_measured_larger_count()
    {
        // This pass's collector ran early and it peaked at 2 GB; the last run's lanes reached 3.8 GB.
        var plan = Plan(14 * Gb, 2000 * Mb, remembered: Remembered(3800, 3500));

        await Assert.That(plan.LaneBytes).IsEqualTo(3800 * Mb);
        await Assert.That(plan.ColdBytes).IsEqualTo(3500 * Mb);
        await Assert.That(plan.Lanes).IsEqualTo(1);
    }

    [Test]
    public async Task Nothing_changes_without_a_measurement()
    {
        var plan = Plan(1 * Gb, 0);

        await Assert.That(plan.Lanes).IsEqualTo(8);
        await Assert.That(plan.Heavy).IsFalse();
        await Assert.That(plan.Note()).IsNull();
    }

    [Test]
    public async Task The_note_names_the_class_last_run_found_and_the_flag_that_leaves_it_out()
    {
        var note = Plan(14 * Gb, 3500 * Mb, remembered: Remembered(3800, 3500)).Note()!;

        await Assert.That(note).Contains($"lanes grew to 3.7 GB last run, running {ForLoop}");
        await Assert.That(note).Contains("1 warm lane, not 8, fit beside a cold run (3.4 GB)");
        await Assert.That(note).Contains("11.2 GB (80% of the 14.0 GB limit)");
        await Assert.That(note).Contains($"--exclude-test-class {ForLoop}");
    }

    [Test]
    public async Task A_first_run_says_what_the_coverage_pass_grew_to()
    {
        var note = Plan(14 * Gb, 3500 * Mb).Note()!;

        await Assert.That(note).Contains("a test process grows to 3.4 GB running the suite; 2 warm lanes, not 8");
        await Assert.That(note).DoesNotContain("--exclude-test-class");
    }

    [Test]
    public async Task Lanes_that_fit_are_named_only_when_they_grow_past_a_gigabyte()
    {
        await Assert.That(Plan(27 * Gb, 750 * Mb).Note()).IsNull();
        await Assert.That(Plan(64 * Gb, 1200 * Mb).Note()).Contains("8 lanes fit beside a cold run");
    }

    [Test]
    public async Task With_w_the_note_says_the_lanes_may_not_fit()
    {
        var note = Plan(14 * Gb, 3500 * Mb, workersSet: true, remembered: Remembered(3500, 3500)).Note()!;

        await Assert.That(note).Contains("8 lanes and a cold run (3.4 GB) may not fit");
        await Assert.That(note).Contains($"fewer lanes (-w) or --exclude-test-class {ForLoop} would");
    }

    // ---- what cold admission projects ------------------------------------------------------------------------------

    private static (bool, long, long) Lane(long mb) => (false, mb * Mb, mb * Mb);
    private static (bool, long, long) ColdRun(long nowMb, long peakMb) => (true, nowMb * Mb, peakMb * Mb);

    public static IEnumerable<Func<(string Case, (bool, long, long)[] Processes, long WarmFloorMb, long ColdMb, long ExpectedMb)>> Projections()
    {
        // 8 lanes at 0.7 GB, and 8 cold runs of the suite just started. Each lane counts at what it
        // holds, each cold run at the most a cold run grows, plus this process and the run to admit.
        yield return () => ("warm lanes count at what they hold",
            [.. Enumerable.Repeat(Lane(700), 8), .. Enumerable.Repeat(ColdRun(100, 100), 8)], 0, 1200,
            500 + 8 * 700 + 9 * 1200);
        // A cold run that has grown past the plan's size counts at its own peak.
        yield return () => ("a cold run past the size counts at its peak", [ColdRun(1500, 2000)], 0, 1200,
            500 + 2000 + 1200);
        // Lanes between heavy mutants hold 0.5 GB, and grow to 3.4 GB within seconds of the next.
        yield return () => ("a heavy class floors the lanes",
            [Lane(500), Lane(3600)], 3400, 3400, 500 + 3400 + 3600 + 3400);
        yield return () => ("nothing running", [], 0, 1200, 500 + 1200);
    }

    [Test]
    public async Task Lanes_not_yet_started_count_at_their_planned_size()
    {
        // 14 GB: 2 planned lanes at 3.4 GB. The cold phase starts first; before any lane is up, two cold
        // runs fit the limit, and the lanes would then take the run to 17 GB.
        var none = MemoryProjection.Project(500 * Mb, [ColdRun(300, 300)], 3400 * Mb, 3400 * Mb, unstartedLanes: 2,
            laneBytes: 3400 * Mb);
        // A fresh worker trying a known killer runs beside the lanes, not instead of one: both reserves stay.
        var freshWorker = MemoryProjection.Project(500 * Mb, [ColdRun(300, 300), Lane(400)], 3400 * Mb, 3400 * Mb,
            unstartedLanes: 2, laneBytes: 3400 * Mb);
        // Once a lane is up it counts as the process it is, at the floor here.
        var oneUp = MemoryProjection.Project(500 * Mb, [ColdRun(300, 300), Lane(400)], 3400 * Mb, 3400 * Mb,
            unstartedLanes: 1, laneBytes: 3400 * Mb);

        await Assert.That(none).IsEqualTo((500 + 3400 + 3400 + 2 * 3400) * Mb);
        await Assert.That(freshWorker).IsEqualTo(none + 3400 * Mb);
        await Assert.That(oneUp).IsEqualTo(none);
    }

    /// <summary>The cold runs memory lets run at once once the lanes have drained: what the time-left estimate
    /// spreads the cold tail over, rather than the CPU's slots alone: 16 GB fits 7 of 1.6 GB, not 16.
    /// </summary>
    [Test]
    public async Task Cold_runs_alone_are_as_many_as_fit_the_budget_and_no_more_than_the_slots()
    {
        var plan = MemoryPlan.Size(8, false, 16 * Gb, 500 * Mb, 1600 * Mb, null);

        await Assert.That(plan.ColdRunsAlone(16)).IsEqualTo(7);
        await Assert.That(plan.ColdRunsAlone(4)).IsEqualTo(4);
        // One always runs, whatever it weighs.
        await Assert.That(MemoryPlan.Size(1, false, 4 * Gb, 500 * Mb, 6000 * Mb, null).ColdRunsAlone(16)).IsEqualTo(1);
        // Nothing measured: the slots stand.
        await Assert.That(MemoryPlan.Size(8, false, 16 * Gb, 500 * Mb, 0, null).ColdRunsAlone(16)).IsEqualTo(16);
    }

    [Test]
    public async Task Lanes_stop_being_held_room_for_once_started_or_the_sweep_ends()
    {
        var meter = new ProcessCpuMeter(TimeProvider.System);
        var plan = MemoryPlan.Size(2, false, 14 * Gb, 500 * Mb, 3400 * Mb, null);
        var lanes = new LaneCount(0, 0);
        var gate = ColdAdmission.ForMachine(meter, plan.Lanes, plan, () => lanes);

        await Assert.That(gate.UnstartedLanes).IsEqualTo(2);
        lanes = new(1, 0);
        await Assert.That(gate.UnstartedLanes).IsEqualTo(1);
        // A lane the sweep grew past the plan reserves nothing more.
        lanes = new(3, 0);
        await Assert.That(gate.UnstartedLanes).IsEqualTo(0);
        lanes = new(0, 0);
        gate.WarmFinished();
        await Assert.That(gate.UnstartedLanes).IsEqualTo(0);
    }

    [Test]
    [Arguments(0, 0, 2)]
    [Arguments(2, 1, 1)]
    [Arguments(3, 1, 1)] // grown to three, one recycled: that lane keeps its room
    [Arguments(3, 2, 2)]
    [Arguments(2, 2, 2)]
    public async Task A_lane_between_workers_keeps_its_room_however_many_the_sweep_grew_to(int started, int between,
        int unstarted)
    {
        // Two lanes planned. The count was the planned lanes less those with a worker, so with three started and one
        // recycled it read 2 - 2 = 0 and the recycled lane went unreserved.
        var plan = MemoryPlan.Size(2, false, 14 * Gb, 500 * Mb, 3400 * Mb, null);
        var gate = ColdAdmission.ForMachine(
            new ProcessCpuMeter(TimeProvider.System),
            plan.Lanes,
            plan,
            () => new(started, between));

        await Assert.That(gate.UnstartedLanes).IsEqualTo(unstarted);
    }

    [Test]
    public async Task Between_the_sweep_and_the_audit_every_planned_lane_keeps_its_room()
    {
        // The orchestrator hands the gate no sweep between the scoring sweep's end and the audit's start, then the
        // audit's, whose lanes have started nothing yet.
        var plan = MemoryPlan.Size(2, false, 14 * Gb, 500 * Mb, 3400 * Mb, null);
        LaneCount? lanes = new LaneCount(2, 0);
        var gate = ColdAdmission.ForMachine(new ProcessCpuMeter(TimeProvider.System), plan.Lanes, plan,
            () => lanes ?? new LaneCount(0, 0));

        await Assert.That(gate.UnstartedLanes).IsEqualTo(0);
        lanes = null;
        await Assert.That(gate.UnstartedLanes).IsEqualTo(2);
        lanes = new LaneCount(0, 0);
        await Assert.That(gate.UnstartedLanes).IsEqualTo(2);
        lanes = new LaneCount(2, 0);
        await Assert.That(gate.UnstartedLanes).IsEqualTo(0);
    }

    [Test]
    public async Task An_admitted_cold_run_counts_before_its_process_is_tracked()
    {
        // One 6000 MB lane and 6000 MB cold runs under a 14 GB limit. The first run is admitted and hasn't started its
        // process. Read from the tracked processes alone, the second would project at one cold run and go, and the two
        // with the lane would need about 18 GB.
        var plan = MemoryPlan.Size(2, false, 14 * Gb, 500 * Mb, 6000 * Mb, null);
        var clock = new SteppedClock();
        var gate = ColdAdmission.ForMachine(new ProcessCpuMeter(clock), plan.Lanes, plan, () => new(plan.Lanes, 0));

        await gate.AdmitAsync(CancellationToken.None);
        var second = gate.AdmitAsync(CancellationToken.None);
        await clock.NextWaitAsync();
        clock.Advance(Pause);
        await clock.NextWaitAsync();

        await Assert.That(plan.Lanes).IsEqualTo(1);
        await Assert.That(second.IsCompleted).IsFalse();
        gate.Finished();
        clock.Advance(Pause);
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(gate.Active).IsEqualTo(1);
    }

    [Test]
    public async Task A_lane_between_a_retired_worker_and_its_replacement_keeps_its_room()
    {
        // Two 3.5 GB lanes and a 3.5 GB cold run under a 14 GB limit. One lane is recycled: its killed worker has left
        // the readings, and without a reserve a second cold run would project at 11,000 MB and go, to 14,500 MB once
        // the replacement grows.
        var meter = new ProcessCpuMeter(TimeProvider.System);
        var plan = MemoryPlan.Size(2, false, 14 * Gb, 500 * Mb, 3500 * Mb, null);
        var between = 0;
        var gate = ColdAdmission.ForMachine(meter, plan.Lanes, plan, () => new(2, between));
        var live = new[] { Lane(3500), ColdRun(3500, 3500) };

        between = 1;
        var projected = MemoryProjection.Project(500 * Mb, live, plan.WarmFloor, 3500 * Mb, gate.UnstartedLanes,
            plan.LaneBytes);

        await Assert.That(gate.UnstartedLanes).IsEqualTo(1);
        await Assert.That(projected).IsEqualTo(14_500 * Mb);
        await Assert.That(projected).IsGreaterThan(plan.LimitBytes);
        between = 0;
        await Assert.That(gate.UnstartedLanes).IsEqualTo(0);
    }

    [Test]
    public async Task The_first_cold_run_waits_for_the_lanes_only_where_it_would_cross_a_known_limit()
    {
        // Over the limit while the sweep runs: it waits, and goes once the sweep ends whatever the reading.
        var clock = new SteppedClock();
        var over = new ColdAdmission(10, () => 0, budgetBytes: 800, () => 1100, memoryFreeRuns: 4,
            clock, limitBytes: 1000);
        var waiting = over.AdmitAsync(CancellationToken.None);
        await clock.NextWaitAsync();
        clock.Advance(Pause);
        await clock.NextWaitAsync();
        await Assert.That(waiting.IsCompleted).IsFalse();
        over.WarmFinished();
        clock.Advance(Pause);
        var wait = await waiting.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(wait.Memory).IsEqualTo(2 * Pause);

        // Under the limit, or with no limit known: the one run that always proceeds does, without waiting.
        var under = new ColdAdmission(10, () => 0, budgetBytes: 800, () => 900, memoryFreeRuns: 4,
            clock, limitBytes: 1000);
        var unlimited = new ColdAdmission(10, () => 0, budgetBytes: 800, () => 1100, memoryFreeRuns: 4,
            clock);
        await Assert.That(under.AdmitAsync(CancellationToken.None).IsCompletedSuccessfully).IsTrue();
        await Assert.That(unlimited.AdmitAsync(CancellationToken.None).IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task A_cold_run_s_peak_is_read_without_any_admission_waiting()
    {
        var meter = new ProcessCpuMeter(TimeProvider.System);
        using var self = System.Diagnostics.Process.GetCurrentProcess();

        meter.Track(self, cold: true);

        self.Refresh();
        await Assert.That(meter.LargestColdBytes).IsGreaterThanOrEqualTo(self.WorkingSet64 / 2);
    }

    /// <summary>The cold-peak watcher, admission and a lane's <c>Usage()</c> read the same <c>Process</c> from
    /// different threads, and <c>Refresh()</c> drops what another's getter has just made sure of.</summary>
    [Test]
    public async Task Reads_of_one_process_from_several_threads_do_not_throw()
    {
        var meter = new ProcessCpuMeter(TimeProvider.System);
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        meter.Track(self, cold: true);

        var until = DateTime.UtcNow + TimeSpan.FromSeconds(1);
        var readers = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
        {
            while (DateTime.UtcNow < until)
            {
                _ = i % 2 == 0 ? meter.ProjectedBytes(0, Mb) : (long)meter.SampleCores();
                ProcessCpuMeter.Read(self, () =>
                {
                    self.Refresh();
                    return self.WorkingSet64;
                });
            }
        })).ToArray();

        await Task.WhenAll(readers);
        await Assert.That(meter.LargestColdBytes).IsGreaterThan(0);
    }

    [Test]
    [MethodDataSource(nameof(Projections))]
    public async Task The_projection_counts_the_warm_lanes_and_each_cold_run_at_its_kind(string @case,
        (bool, long, long)[] processes, long warmFloorMb, long coldMb, long expectedMb)
    {
        var projected = MemoryProjection.Project(500 * Mb, processes, warmFloorMb * Mb, coldMb * Mb);

        await Assert.That(projected).IsEqualTo(expectedMb * Mb);
    }

    [Test]
    public async Task Runs_up_to_one_per_lane_wait_once_they_would_cross_the_limit()
    {
        // Under the limit but over the budget: the unchecked run still goes, as it always has.
        var underClock = new SteppedClock();
        var underLimit = new ColdAdmission(10, () => 3, budgetBytes: 800, () => 900, memoryFreeRuns: 4,
            underClock, limitBytes: 1000);
        await underLimit.AdmitAsync(CancellationToken.None);
        await underClock.Drive(underLimit.AdmitAsync(CancellationToken.None), Pause);

        // Over the limit once one is running: it waits like any other, until a run ends and gives its memory back.
        var clock = new SteppedClock();
        ColdAdmission? overLimit = null;
        overLimit = new ColdAdmission(10, () => 3, budgetBytes: 800, () => 400 + 500 * (overLimit!.Active + 1),
            memoryFreeRuns: 4, clock, limitBytes: 1000);
        await overLimit.AdmitAsync(CancellationToken.None);
        var waiting = overLimit.AdmitAsync(CancellationToken.None);
        await clock.NextWaitAsync();
        clock.Advance(Pause);
        await clock.NextWaitAsync();
        await Assert.That(waiting.IsCompleted).IsFalse();
        overLimit.Finished();
        clock.Advance(Pause);
        await waiting.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task A_run_that_waited_behind_another_is_still_held_at_the_limit_once_that_one_ends()
    {
        // The lanes hold the memory, not the cold run: when it ends the projection is still over the limit, and the
        // waiter is now the one run that always proceeds, which a known limit holds while the sweep runs.
        var reads = 0;
        var clock = new SteppedClock();
        var gate = new ColdAdmission(10, () => 3, budgetBytes: 800, () => reads++ == 0 ? 900 : 1100,
            memoryFreeRuns: 4, clock, limitBytes: 1000);
        await gate.AdmitAsync(CancellationToken.None);
        var waiting = gate.AdmitAsync(CancellationToken.None);

        gate.Finished();
        await clock.NextWaitAsync();
        clock.Advance(Pause);
        await clock.NextWaitAsync();
        await Assert.That(waiting.IsCompleted).IsFalse();

        gate.WarmFinished();
        clock.Advance(Pause);
        await waiting.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task A_lane_retiring_while_the_processes_are_read_keeps_its_room()
    {
        // The lane count is read on both sides of the process readings: a lane that retires (or starts its
        // replacement) between them would otherwise drop out of both.
        var meter = new ProcessCpuMeter(TimeProvider.System);
        var reads = 0;

        var changing = meter.ProjectedBytes(0, Mb, () => reads++ == 0 ? 0 : 1, laneBytes: 8 * Gb);
        var none = meter.ProjectedBytes(0, Mb, () => 0, laneBytes: 8 * Gb);

        await Assert.That(reads).IsEqualTo(2);
        await Assert.That(changing - none).IsGreaterThan(7 * Gb);
    }

    // ---- fresh workers' tries at cold mutants ----------------------------------------------------------------

    [Test]
    public async Task Where_the_lanes_do_not_fit_a_fresh_worker_s_try_waits_for_room_for_one_more_lane()
    {
        // 14 GB: one 4.8 GB lane beside one 4.8 GB cold run. Its 4 probe slots let 4 tries start beside them,
        // each able to grow like a lane. One try fits beside the lane; a second, or a cold run beside the first, would
        // take the run past the limit. Scaled ten times: the projection counts the test host's own working set, which
        // the suites running beside this test grow by gigabytes, and at these sizes that alone held the last
        // waiter past its deadline in CI.
        var plan = MemoryPlan.Size(8, false, 140 * Gb, 5000 * Mb, 48000 * Mb, null);
        var clock = new SteppedClock();
        var gate = ColdAdmission.ForMachine(new ProcessCpuMeter(clock), plan.Lanes, plan, () => new(0, 0));

        await Assert.That(plan.Lanes).IsEqualTo(1);
        await Assert.That(plan.Heavy).IsTrue();
        await gate.AdmitFreshAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        var second = gate.AdmitFreshAsync(CancellationToken.None);
        var cold = gate.AdmitAsync(CancellationToken.None);
        // Both read, wait, and read again.
        await clock.NextWaitAsync();
        await clock.NextWaitAsync();
        clock.Advance(Pause);
        await clock.NextWaitAsync();
        await clock.NextWaitAsync();

        await Assert.That(second.IsCompleted).IsFalse();
        await Assert.That(cold.IsCompleted).IsFalse();

        // The first try ends: one of the two waiting gets its room, and the other waits on it.
        gate.FreshFinished();
        clock.Advance(Pause);
        await Task.WhenAny(second, cold).WaitAsync(TimeSpan.FromSeconds(10));
        await clock.NextWaitAsync();
        clock.Advance(Pause);
        await clock.NextWaitAsync();
        await Assert.That(second.IsCompleted && cold.IsCompleted).IsFalse();
        await Assert.That(gate.FreshActive + gate.Active).IsEqualTo(1);

        if (second.IsCompleted)
        {
            gate.FreshFinished();
        }
        else
        {
            gate.Finished();
        }
        clock.Advance(Pause);
        await Task.WhenAll(second, cold).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task Where_the_lanes_fit_fresh_workers_tries_go_without_a_reading()
    {
        // 8 lanes at 0.75 GB fit 16 GB with room to spare. Every probe slot's try goes at once, however many
        // are running; a reading here would only pace the probes.
        var plan = MemoryPlan.Size(8, false, 16 * Gb, 500 * Mb, 750 * Mb, null);
        var gate = ColdAdmission.ForMachine(
            new ProcessCpuMeter(TimeProvider.System),
            plan.Lanes,
            plan,
            () => new(0, 0));

        await Assert.That(plan.Heavy).IsFalse();
        for (var i = 0; i < 16; i++)
        {
            await Assert.That(gate.AdmitFreshAsync(CancellationToken.None).IsCompletedSuccessfully).IsTrue();
        }
        await Assert.That(gate.FreshActive).IsEqualTo(16);

        // Nor does a gate without the coverage pass's sizes, or without a limit.
        var unsized = ColdAdmission.ForMachine(new ProcessCpuMeter(TimeProvider.System), 8, MemoryPlan.Size(8, false, 16 * Gb, 500 * Mb, 0,
            null));
        var unlimited = new ColdAdmission(10, () => 0, budgetBytes: 800, () => 0, memoryFreeRuns: 4,
            new SteppedClock(), freshProjectedBytes: () => 2000);
        await Assert.That(unsized.AdmitFreshAsync(CancellationToken.None).IsCompletedSuccessfully).IsTrue();
        await Assert.That(unlimited.AdmitFreshAsync(CancellationToken.None).IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task A_try_that_never_fits_goes_once_the_sweep_has_ended_and_nothing_else_runs()
    {
        var clock = new SteppedClock();
        var gate = new ColdAdmission(10, () => 0, budgetBytes: 800, () => 0, memoryFreeRuns: 4,
            clock, limitBytes: 1000, freshProjectedBytes: () => 2000);

        await gate.AdmitAsync(CancellationToken.None);
        var waiting = gate.AdmitFreshAsync(CancellationToken.None);
        await clock.NextWaitAsync();
        clock.Advance(Pause);
        await clock.NextWaitAsync();
        await Assert.That(waiting.IsCompleted).IsFalse();

        // The lanes are done, but a cold run still holds memory it will give back.
        gate.WarmFinished();
        clock.Advance(Pause);
        await clock.NextWaitAsync();
        await Assert.That(waiting.IsCompleted).IsFalse();

        gate.Finished();
        clock.Advance(Pause);
        var wait = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(wait).IsEqualTo(3 * Pause);
    }

    [Test]
    public async Task After_the_sweep_the_first_cold_run_still_waits_for_a_try_that_holds_memory()
    {
        // The first cold run goes whatever the reading once the lanes are done, since nothing else will free memory.
        // A try in flight will, so the run waits for it where the two would cross the limit.
        var clock = new SteppedClock();
        var gate = new ColdAdmission(10, () => 0, budgetBytes: 800, () => 1100, memoryFreeRuns: 4,
            clock, limitBytes: 1000, freshProjectedBytes: () => 500);
        await gate.AdmitFreshAsync(CancellationToken.None);
        gate.WarmFinished();

        var waiting = gate.AdmitAsync(CancellationToken.None);
        await clock.NextWaitAsync();
        clock.Advance(Pause);
        await clock.NextWaitAsync();
        await Assert.That(waiting.IsCompleted).IsFalse();

        gate.FreshFinished();
        clock.Advance(Pause);
        var wait = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(wait.Memory).IsEqualTo(2 * Pause);
    }

    private const long OwnBytes = 500 * Mb;
    private const long WorkerBytes = 4000 * Mb;
    private const long WarmFloor = 3400 * Mb;
    private const long ColdBytes = 4800 * Mb;

    private static ProcessCpuMeter MeterWithFixedMemory() =>
        new(TimeProvider.System, ownWorkingSet: () => OwnBytes, readWorkingSet: (_, _) => (WorkerBytes, WorkerBytes));

    [Test]
    public async Task An_admitted_try_counts_at_a_lane_s_size_until_its_worker_is_tracked()
    {
        // A try's control and its run are two workers, one after the other: between them, and before the first, it
        // holds no process, and a cold run or another try read then would take its room.
        var meter = MeterWithFixedMemory();

        long Projected(int admitted) => meter.ProjectedBytes(WarmFloor, ColdBytes, admittedFresh: () => admitted);

        await Assert.That(Projected(0)).IsEqualTo(OwnBytes + ColdBytes);
        await Assert.That(Projected(2)).IsEqualTo(OwnBytes + ColdBytes + 2 * WarmFloor);

        // Once its worker is up, the worker is what counts, at what it holds or the floor: not both.
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        meter.Track(self, freshTry: true);
        await Assert.That(Projected(1)).IsEqualTo(OwnBytes + ColdBytes + WorkerBytes);
        await Assert.That(Projected(0)).IsEqualTo(OwnBytes + ColdBytes + WorkerBytes);
    }

    [Test]
    public async Task A_killed_try_s_worker_still_exiting_does_not_stand_for_the_next_try()
    {
        // A kill doesn't wait for the exit: the finished try's worker is still readable when the next try is
        // admitted, and must not cancel that try's room.
        var meter = MeterWithFixedMemory();

        long Projected() => meter.ProjectedBytes(WarmFloor, ColdBytes, admittedFresh: () => 1);

        using var self = System.Diagnostics.Process.GetCurrentProcess();
        meter.Track(self, freshTry: true);
        await Assert.That(Projected()).IsEqualTo(OwnBytes + ColdBytes + WorkerBytes);

        // The first try ends and the next is admitted before the worker has gone.
        meter.Retire(self);
        await Assert.That(Projected()).IsEqualTo(OwnBytes + ColdBytes + WorkerBytes + WarmFloor);
    }

    [Test]
    public async Task The_one_more_process_for_a_try_is_a_lane_not_a_cold_run()
    {
        var cold = MemoryProjection.Project(500 * Mb, [Lane(400)], 3400 * Mb, 4800 * Mb, laneBytes: 3400 * Mb);
        var fresh = MemoryProjection.Project(500 * Mb, [Lane(400)], 3400 * Mb, 4800 * Mb, laneBytes: 3400 * Mb,
            nextWarm: true);

        await Assert.That(cold).IsEqualTo((500 + 3400 + 4800) * Mb);
        await Assert.That(fresh).IsEqualTo((500 + 3400 + 3400) * Mb);
    }

    // ---- which class grows the lanes -------------------------------------------------------------------------------

    private const string Parser = "Fluid.Tests.ParserTests";

    [Test]
    public async Task The_class_whose_runs_grow_a_lane_most_often_is_named()
    {
        var lanes = new LaneMemory();
        // The parser's tests cover nearly every mutant, ForLoopUsageTests a quarter; only its runs grow a lane.
        for (var i = 0; i < 40; i++)
        {
            var heavy = i % 4 == 0;
            lanes.Read(Id(), (500 * Mb, 3600 * Mb, i == 0), (heavy ? 3400 * Mb : 520 * Mb, 3600 * Mb),
                heavy ? [Parser, ForLoop] : [Parser]);
        }

        var heaviest = lanes.Heaviest()!.Value;

        await Assert.That(heaviest.Class).IsEqualTo(ForLoop);
        await Assert.That(heaviest.GrownBytes).IsEqualTo(2900 * Mb);
        await Assert.That(lanes.LargestBytes).IsEqualTo(3600 * Mb);
        await Assert.That(lanes.Note()).Contains($"--exclude-test-class {ForLoop}");
    }

    [Test]
    public async Task No_class_is_named_on_too_few_runs_or_too_little_growth()
    {
        var few = new LaneMemory();
        few.Read(Id(), (500 * Mb, 500 * Mb, true), (3400 * Mb, 3400 * Mb), [ForLoop]);
        few.Read(Id(), (500 * Mb, 3400 * Mb, true), (3400 * Mb, 3400 * Mb), [ForLoop]);

        var small = new LaneMemory();
        for (var i = 0; i < 10; i++)
        {
            small.Read(
                Id(),
                (400 * Mb, 400 * Mb, true),
                (700 * Mb, 700 * Mb),
                ["NodaTime.Test.TypeInitializationTest"]);
        }

        await Assert.That(few.Heaviest()).IsNull();
        await Assert.That(small.Heaviest()!.Value.GrownBytes).IsEqualTo(300 * Mb);
        // Named in history, but too small to be worth a note.
        await Assert.That(small.Note()).IsNull();
    }

    // ---- what the next run sizes a lane at ------------------------------------------------------------------

    private const string Prefix = "Parlot.Tests.PrefixDispatchTests";

    private static int lastId;

    /// <summary>A mutant id no other reading has.</summary>
    private static int Id() => Interlocked.Increment(ref lastId);

    /// <summary>A lane's run of mutants: it starts fresh at <paramref name="freshMb"/> and each mutant grows it by the
    /// next of <paramref name="growthsMb"/>, its peak rising with it.</summary>
    private static void Lane(LaneMemory lanes, long freshMb, IEnumerable<long> growthsMb, string[] covering)
    {
        var held = freshMb * Mb;
        var fresh = true;
        foreach (var g in growthsMb)
        {
            lanes.Read(Id(), (held, held, fresh), (held + g * Mb, held + g * Mb), covering);
            held += g * Mb;
            fresh = false;
        }
    }

    [Test]
    public async Task One_mutant_that_grows_a_lane_far_does_not_size_every_lane()
    {
        // Six lanes of ~0.6 GB that grow by tens of MB a mutant, and one mutant that takes lane 1 from 2.2 GB to
        // 8.8 GB (the lane is then replaced, over its share). Every lane at 8.8 GB would leave one warm lane.
        var lanes = new LaneMemory();
        for (var lane = 0; lane < 6; lane++)
        {
            Lane(lanes, 600, Enumerable.Repeat(40L, 40), [Prefix]);
        }
        lanes.Read(Id(), (2200 * Mb, 2200 * Mb, false), (8800 * Mb, 9100 * Mb), [Prefix]);

        var record = MemoryRecord.Observe("setup", lanes, null, 2300 * Mb, 2700 * Mb, 20_001);
        var next = Plan(22 * Gb, 2300 * Mb, own: 300 * Mb, remembered: record);

        await Assert.That(lanes.LargestBytes).IsEqualTo(9100 * Mb);
        await Assert.That(record.LaneBytes).IsEqualTo(640 * Mb);
        // Sized from the coverage pass again, as the first run was.
        await Assert.That(next.LaneBytes).IsEqualTo(2300 * Mb);
        await Assert.That(next.Lanes).IsEqualTo(6);
    }

    [Test]
    public async Task What_a_lane_keeps_from_one_mutant_to_the_next_is_not_what_the_next_run_sizes_from()
    {
        // One lane ran every mutant and kept a little of each, to 9.4 GB. The lane ceiling replaces a
        // lane that keeps too much, so that is not what a lane grows to beside others: what one mutant adds is.
        var lanes = new LaneMemory();
        Lane(lanes, 600, Enumerable.Repeat(4L, 2200), [Prefix]);

        var record = MemoryRecord.Observe("setup", lanes, null, 2300 * Mb, 2700 * Mb, 20_001);

        await Assert.That(lanes.LargestBytes).IsEqualTo((600 + 4 * 2200) * Mb);
        await Assert.That(record.LaneBytes).IsEqualTo(604 * Mb);
        await Assert.That(Plan(22 * Gb, 2300 * Mb, own: 300 * Mb, remembered: record).Lanes).IsEqualTo(6);
    }

    [Test]
    public async Task A_class_whose_mutants_each_grow_a_lane_still_cuts_the_lanes()
    {
        // Each mutant ForLoopUsageTests covers compiles with Roslyn, and grows a fresh lane by 3.4 GB.
        var lanes = new LaneMemory();
        for (var lane = 0; lane < 8; lane++)
        {
            Lane(lanes, 500, [3400, 20, 20], [Parser, ForLoop]);
        }

        var record = MemoryRecord.Observe("setup", lanes, null, 3500 * Mb, 3500 * Mb, 20_001);
        var next = Plan(14 * Gb, 3500 * Mb, remembered: record);

        await Assert.That(record.LaneBytes).IsEqualTo(3900 * Mb);
        await Assert.That(record.Heaviest).IsEqualTo(ForLoop);
        await Assert.That(next.Lanes).IsEqualTo(1);
        await Assert.That(next.Note()).Contains($"--exclude-test-class {ForLoop}");
    }

    [Test]
    public async Task A_peak_counts_against_the_mutant_it_rose_in_only()
    {
        // A lane peaked at 5.5 GB inside a mutant and fell back to 0.9 GB after it. The peak is the
        // mutant's growth; the mutants after it, in the same worker, read the same lifetime peak but didn't raise it.
        var lanes = new LaneMemory();
        for (var i = 0; i < 3; i++)
        {
            lanes.Read(Id(), (700 * Mb, 800 * Mb, true), (900 * Mb, 5500 * Mb), ["NodaTime.Test.LocalDateTest"]);
            for (var j = 0; j < 20; j++)
            {
                lanes.Read(
                    Id(),
                    (900 * Mb, 5500 * Mb, false),
                    (900 * Mb, 5500 * Mb),
                    ["NodaTime.Test.LocalDateTest"]);
            }
        }

        var record = MemoryRecord.Observe("setup", lanes, null, 1100 * Mb, 1600 * Mb, 20_001);

        await Assert.That(record.LaneBytes).IsEqualTo(700 * Mb + 4800 * Mb);

        var once = new LaneMemory();
        once.Read(Id(), (700 * Mb, 800 * Mb, true), (900 * Mb, 5500 * Mb), ["NodaTime.Test.LocalDateTest"]);
        for (var j = 0; j < 20; j++)
        {
            once.Read(Id(), (900 * Mb, 5500 * Mb, false), (900 * Mb, 5500 * Mb), ["NodaTime.Test.LocalDateTest"]);
        }

        await Assert.That(MemoryRecord.Observe("setup", once, null, 1100 * Mb, 1600 * Mb, 20_001).LaneBytes)
            .IsEqualTo(700 * Mb);
    }

    [Test]
    public async Task Spikes_count_for_each_mutant_where_the_peak_is_reset_before_it()
    {
        // On Linux the lanes reset a worker's high-water mark before each mutant, so three mutants that each spike to
        // 5.5 GB in one worker and fall back read as three spikes, not one.
        var lanes = new LaneMemory();
        lanes.Read(Id(), (700 * Mb, 700 * Mb, true), (900 * Mb, 5500 * Mb), ["NodaTime.Test.LocalDateTest"]);
        for (var i = 0; i < 2; i++)
        {
            lanes.Read(Id(), (900 * Mb, 900 * Mb, false), (900 * Mb, 5500 * Mb), ["NodaTime.Test.LocalDateTest"]);
        }

        await Assert.That(lanes.ReachBytes).IsEqualTo(700 * Mb + 4600 * Mb);
    }

    [Test]
    public async Task A_fresh_lane_counts_though_its_first_mutant_moved_to_another_worker()
    {
        // A worker's first mutant was rechecked in a fresh worker: it has no reading of its own, but the worker's size
        // before it is still a fresh lane's.
        var lanes = new LaneMemory();
        lanes.ObserveFresh(600 * Mb);
        for (var i = 0; i < 3; i++)
        {
            lanes.Observe(Id(), (900 * Mb, 900 * Mb), (1000 * Mb, 1000 * Mb), [Prefix]);
        }

        await Assert.That(lanes.ReachBytes).IsEqualTo(700 * Mb);
    }

    [Test]
    public async Task A_mutant_read_in_two_workers_counts_once_for_its_classes_at_its_larger_growth()
    {
        // A warm-first recheck: the mutant grew its first worker by 1 GB, and its fresh replacement by 40 MB.
        var lanes = new LaneMemory();
        var once = Id();
        for (var i = 0; i < 3; i++)
        {
            lanes.Read(once, (200 * Mb, 200 * Mb, true), (1200 * Mb, 1200 * Mb), [ForLoop]);
        }

        // Read three times, it is still one mutant: not enough to name a class or size a lane.
        await Assert.That(lanes.Heaviest()).IsNull();
        await Assert.That(lanes.ReachBytes).IsEqualTo(0);

        for (var i = 0; i < 2; i++)
        {
            var m = Id();
            lanes.Read(m, (200 * Mb, 200 * Mb, false), (1200 * Mb, 1200 * Mb), [ForLoop]);
            lanes.Read(m, (200 * Mb, 200 * Mb, true), (240 * Mb, 240 * Mb), [ForLoop]);
        }

        await Assert.That(lanes.Heaviest()).IsEqualTo(((string, long)?)(ForLoop, 1000 * Mb));
        await Assert.That(lanes.ReachBytes).IsEqualTo(200 * Mb + 1000 * Mb);
    }

    [Test]
    public async Task A_mutant_run_again_counts_once()
    {
        // A mutant requeued after a cooperative timeout is read again: two mutants are not three.
        var lanes = new LaneMemory();
        var (a, b) = (Id(), Id());
        foreach (var m in new[] { a, b, a })
        {
            lanes.Read(m, (500 * Mb, 500 * Mb, true), (3900 * Mb, 3900 * Mb), [ForLoop]);
        }

        await Assert.That(lanes.ReachBytes).IsEqualTo(0);

        lanes.Read(Id(), (500 * Mb, 500 * Mb, false), (600 * Mb, 600 * Mb), [ForLoop]);

        await Assert.That(lanes.ReachBytes).IsEqualTo(600 * Mb);
    }

    [Test]
    public async Task A_worker_s_peak_can_be_reset_on_linux()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var process = System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo("sleep", "30") { UseShellExecute = false })!;
        try
        {
            var worker = new Worker(process, Task.FromResult(""), prg: false, testCount: 0, TimeProvider.System);

            await Assert.That(worker.ResetPeak()).IsTrue();
        }
        finally
        {
            process.Kill();
        }
    }

    /// <summary>macOS reports a peak of 0 for a running process, which read as nothing measured: lanes never grew and
    /// the memory plan had no sizes.</summary>
    [Test]
    public async Task A_worker_s_peak_is_never_below_what_it_holds()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var usage = new Worker(self, Task.FromResult(""), prg: false, testCount: 0, TimeProvider.System).Usage()!.Value;

        await Assert.That(usage.Bytes).IsGreaterThan(0);
        await Assert.That(usage.PeakBytes).IsGreaterThanOrEqualTo(usage.Bytes);
    }

    [Test]
    public async Task Too_few_readings_keep_the_last_run_s_size()
    {
        var lanes = new LaneMemory();
        Lane(lanes, 500, [3400, 20], [ForLoop]);

        var record = MemoryRecord.Observe("setup", lanes, Remembered(3900, 3500), 3500 * Mb, 0, 20_001);

        await Assert.That(lanes.ReachBytes).IsEqualTo(0);
        await Assert.That(record.LaneBytes).IsEqualTo(3900 * Mb);
    }

    [Test]
    public async Task The_note_names_a_class_only_where_last_run_s_lanes_set_the_size()
    {
        // The coverage pass cuts the lanes to 6; last run's lanes, at 1 GB, had nothing to do with it.
        var note = Plan(22 * Gb, 2300 * Mb, own: 300 * Mb, remembered: Remembered(1000, 2700, Prefix)).Note()!;

        await Assert.That(note).Contains("a test process grows to 2.2 GB running the suite; 6 warm lanes, not 8");
        await Assert.That(note).DoesNotContain(Prefix);
        await Assert.That(note).DoesNotContain("--exclude-test-class");
    }

    // ---- kept in history -------------------------------------------------------------------------------------------

    [Test]
    public async Task A_record_written_before_lanes_were_sized_from_one_mutant_s_growth_is_not_read_for_lanes()
    {
        // A history whose lane size is the worst lane a run saw, kept and all.
        var path = Path.GetTempFileName();
        try
        {
            var file = new Mutato.Cli.HistoryProto.HistoryFile { Version = 1, Runs = 3 };
            file.Memory.Add(new Mutato.Cli.HistoryProto.Memory
            {
                Setup = "setup",
                Heaviest = "Parlot.Tests.RewriteTests",
                LaneBytes = (ulong)(9400 * Mb),
                ColdBytes = (ulong)(2700 * Mb),
                SeenDay = 20_000,
            });
            await using (var s = File.Create(path))
            {
                Google.Protobuf.MessageExtensions.WriteTo(file, s);
            }

            var back = RunHistory.Load(path, TextWriter.Null).Memory.Single();

            await Assert.That(back.LaneBytes).IsEqualTo(0);
            await Assert.That(back.ColdBytes).IsEqualTo(2700 * Mb);
            await Assert.That(Plan(22 * Gb, 2300 * Mb, own: 300 * Mb, remembered: back).Lanes).IsEqualTo(6);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task History_keeps_one_memory_record_per_setup_the_latest_run_s()
    {
        var path = Path.GetTempFileName();
        try
        {
            var first = new RunHistory().Next(new Dictionary<ulong, HistoryEntry>(), Source(), 20_000,
                [new SuiteObservation(null, new MemoryRecord("Fluid.Tests|net10.0|Debug",
                    "Fluid.Tests.ForLoopUsageTests", 3400 * Mb, 3500 * Mb, 20_000))]);
            var second = first.Next(new Dictionary<ulong, HistoryEntry>(), Source(), 20_001,
                [new SuiteObservation(null, new MemoryRecord("Fluid.Tests|net10.0|Debug",
                    "Fluid.Tests.ForLoopUsageTests", 3100 * Mb, 3300 * Mb, 20_001))]);
            var other = second.Next(new Dictionary<ulong, HistoryEntry>(), Source(), 20_002,
                [new SuiteObservation(null, new MemoryRecord("Other|net10.0|Debug", "", 0, 900 * Mb, 20_002))]);
            other.Write(path);

            var back = RunHistory.Load(path, TextWriter.Null).Memory;

            await Assert.That(back.Count).IsEqualTo(2);
            await Assert.That(back[0].Setup).IsEqualTo("Other|net10.0|Debug");
            await Assert.That(back[1]).IsEqualTo(new MemoryRecord("Fluid.Tests|net10.0|Debug",
                "Fluid.Tests.ForLoopUsageTests", 3100 * Mb, 3300 * Mb, 20_001));
        }
        finally
        {
            File.Delete(path);
        }
    }

    public static IEnumerable<Func<(string Case, long LaneMb, long PassMb, long ColdMeasuredMb, long ExpectedLaneMb, long ExpectedColdMb)>> Observations()
    {
        // Lanes and cold runs both ran: this run's own measurements.
        yield return () => ("both measured", 3800, 1000, 5000, 3800, 5000);
        // Every cold verdict reused: last run's 6 GB cold peak stands, not the 1 GB coverage pass.
        yield return () => ("no cold run", 3800, 1000, 0, 3800, 6000);
        // A coverage pass above what history remembers still counts.
        yield return () => ("pass above history", 3800, 7000, 0, 3800, 7000);
        // Every warm verdict reused too: last run's lanes stand.
        yield return () => ("nothing ran", 0, 1000, 0, 4000, 6000);
    }

    [Test]
    [MethodDataSource(nameof(Observations))]
    public async Task A_run_keeps_what_the_last_run_measured_of_what_it_did_not_run(string @case, long laneMb,
        long passMb, long coldMeasuredMb, long expectedLaneMb, long expectedColdMb)
    {
        var lanes = new LaneMemory();
        for (var i = 0; laneMb > 0 && i < LaneMemory.NameAfter; i++)
        {
            lanes.Read(Id(), (500 * Mb, 500 * Mb, true), (laneMb * Mb, laneMb * Mb), [ForLoop]);
        }

        var record = MemoryRecord.Observe("setup", lanes, Remembered(4000, 6000), passMb * Mb, coldMeasuredMb * Mb,
            20_001);

        await Assert.That(record.LaneBytes).IsEqualTo(expectedLaneMb * Mb);
        await Assert.That(record.ColdBytes).IsEqualTo(expectedColdMb * Mb);
    }

    [Test]
    public async Task Memory_records_age_out_with_the_history()
    {
        var old = new MemoryRecord("A", "", 0, Gb, 100);

        var folded = MemoryRecord.Fold([old], null, 100 + RunHistory.RetainDays + 1);

        await Assert.That(folded.Count).IsEqualTo(0);
    }

    private static HistorySource Source() => new("abc", "engine", "xunit", 1, 10, "setup");
}

internal static class LaneMemoryReadings
{
    /// <summary>A lane's reading around one mutant, as the sweep takes it: the fresh size first when the mutant is the
    /// worker's first.</summary>
    public static void Read(this LaneMemory lanes, int mutant, (long Bytes, long PeakBytes, bool Fresh) before,
        (long Bytes, long PeakBytes) after, string[] covering)
    {
        if (before.Fresh)
        {
            lanes.ObserveFresh(before.Bytes);
        }

        lanes.Observe(mutant, (before.Bytes, before.PeakBytes), after, covering);
    }
}
