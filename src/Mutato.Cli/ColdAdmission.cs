using System.Collections.Concurrent;
using System.Diagnostics;

namespace Mutato.Cli;

/// <summary>
/// Decides when the next cold one-shot may start while the warm sweep is running (#385). Cold runs
/// overlap the sweep so their JIT and suite time hide behind warm work, but they share the CPU with
/// it, and every warm budget was sized on a quiet box. Started freely, they doubled the test
/// processes on the machine, and an overloaded test overruns its watchdog: on Shouldly that made 73
/// mutants hard-kill that survive at 4 lanes, and 23 of a sample of 24 of those survive the real
/// suite.
/// <para>
/// The gate measures CPU instead of counting slots, because slots read wrong in both directions. A
/// fixed cap slows a suite whose lanes are parked on hangs (Polly: 53 → 77 s with the CPU mostly
/// idle), and a shared process cap would keep cold out entirely whenever every lane is busy.
/// </para>
/// <para>
/// It measures memory too, because a run parked on a hang costs no CPU but keeps its memory. With only
/// the CPU reading, Kevlar's 8 lanes stayed under budget, 16 cold runs joined them, and 16 GB ran out.
/// Memory only limits cold runs beyond one per lane, the concurrency a run has always been sized for,
/// so that an overestimate can't leave a run slower than a fixed slot per lane would.
/// </para>
/// <para>
/// What memory counts changed with #609, where NodaTime (12 GB) and Fluid (14 GB) were OOM-killed by their cap without
/// the projection holding anything back. It could only hold back runs past one per lane, and the processes inside that
/// allowance were enough: NodaTime's 8 lanes and 8 unchecked cold runs at about 0.7 GB each, and Fluid's lanes, each of
/// which grew past 3 GB within seconds of the sweep's start. Once the coverage pass has
/// measured the suite (<see cref="MemoryPlan"/>), the projection counts each lane at what it holds, or at what the
/// heaviest test class grows one to when that class is what makes the run not fit, and every cold run at the largest a
/// cold run grows. The runs up to one per lane are then held back only where that would cross the cgroup's limit
/// itself, which leaves them free wherever the run was sized right; past them the budget applies as before.
/// </para>
/// <para>
/// One cold run may always proceed, so cold can't starve however busy the sweep gets, except where it would cross a
/// known cgroup limit while the warm sweep still holds memory: under a tight cap that one run is what OOM-kills the
/// whole run, and the lanes will give their memory back. It waits for them then, and goes once the sweep ends whatever
/// the reading, since nothing else will free memory, so cold still can't starve; unless a fresh worker's try is in
/// flight, which will (#626). The CPU reading
/// stops counting when the warm sweep ends, since no budget is left to disturb; memory keeps counting.
/// The gate decides only when a run starts. A cold verdict comes from its own fresh process, so the
/// order can't change it.
/// </para>
/// <para>
/// A fresh worker's try at a cold mutant (last run's killer, or the cold probe) doesn't go through that admission: it
/// runs a lane's few tests, and behind admission, which prices every process as a whole-suite run, Kevlar's probes ran
/// one at a time at 24 lanes and outlasted the warm phase by 58 s. Where the lanes don't fit at their expected size, a
/// try still grows like a lane, and Fluid's probe slots let 4 such workers start beside a lane and a cold run that a
/// 14 GB cap only had room for together (#626). So there, and only there, a try is held to the cgroup's limit as the
/// runs up to one per lane are, at one more warm process of the lane's size (<see cref="AdmitFreshAsync"/>). Where the
/// lanes fit, it goes without a reading, as before.
/// </para>
/// </summary>
internal sealed class ColdAdmission
{
    /// <summary>The share of the machine's logical CPUs the run may use before cold runs wait. Above
    /// the physical core count on an SMT machine, because 0.7 × 16 threads was the prototype that
    /// took Shouldly to 10 hard-kills while leaving Polly room to overlap.</summary>
    public const double MachineShare = 0.7;

    /// <summary>The share of the memory available to this process that the projection may reach before
    /// cold runs wait. <see cref="ProcessCpuMeter.ProjectedBytes"/> already overestimates, so this
    /// leaves room for what it can't see, not for what it counts.</summary>
    public const double MemoryShare = 0.8;

    /// <summary>The pace of admissions. Every cold run that hangs ends the whole run one hard-kill budget
    /// after it started, so a slower pace is paid in wall time: 300 ms cost Polly about 2 s.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(100);

    private readonly double budgetCores;
    private readonly Func<double> coresInUse;
    private readonly long budgetBytes;
    private readonly long limitBytes;
    private readonly Func<long> projectedBytes;
    private readonly int memoryFreeRuns;
    private readonly int plannedLanes;
    private readonly Func<LaneCount>? lanes;
    private readonly Func<Task> pause;
    // Admissions go through one at a time, so a burst of waiting runs can't all read the same idle
    // sample and start together.
    private readonly SemaphoreSlim turn = new(1);
    private readonly SemaphoreSlim freshTurn = new(1);
    private readonly Lock decide = new();
    private readonly Func<long>? freshProjectedBytes;
    private int active;
    private int freshActive;
    private volatile bool warmFinished;

    /// <param name="budgetCores">Cores in use above which cold runs wait.</param>
    /// <param name="coresInUse">Cores the run has used since the previous call.</param>
    /// <param name="budgetBytes">Projected memory above which cold runs wait.</param>
    /// <param name="projectedBytes">Memory the run is projected to use with one more process.</param>
    /// <param name="memoryFreeRuns">How many cold runs are held only to <paramref name="limitBytes"/>, not to the
    /// budget.</param>
    /// <param name="pause">The wait between readings.</param>
    /// <param name="limitBytes">Projected memory above which even those runs wait; with no limit they don't look at
    /// memory.</param>
    /// <param name="plannedLanes">The warm lanes the sweep runs, until <see cref="WarmFinished"/>
    /// (<see cref="UnstartedLanes"/>).</param>
    /// <param name="lanes">How many lanes have started a worker, and how many are between workers.</param>
    /// <param name="freshProjectedBytes">Memory the run is projected to use with one more fresh worker, which a try
    /// waits to bring under <paramref name="limitBytes"/>; null, or no limit, and tries don't look at memory.</param>
    public ColdAdmission(double budgetCores, Func<double> coresInUse, long budgetBytes, Func<long> projectedBytes,
        int memoryFreeRuns, Func<Task> pause, long limitBytes = long.MaxValue, int plannedLanes = 0,
        Func<LaneCount>? lanes = null, Func<long>? freshProjectedBytes = null)
    {
        this.freshProjectedBytes = limitBytes == long.MaxValue ? null : freshProjectedBytes;
        this.plannedLanes = plannedLanes;
        this.lanes = lanes;
        this.budgetCores = budgetCores;
        this.coresInUse = coresInUse;
        this.budgetBytes = budgetBytes;
        this.limitBytes = limitBytes;
        this.projectedBytes = projectedBytes;
        this.memoryFreeRuns = memoryFreeRuns;
        this.pause = pause;
    }

    /// <param name="memory">What the coverage pass measured. Without a cold run's size the projection falls back to
    /// the largest process times the count, and the runs up to one per lane go without looking at memory.</param>
    /// <param name="laneCount">The lanes of the sweep running now: how many have started a worker, and how many are
    /// between a retired worker and its replacement. Null when none will.</param>
    public static ColdAdmission ForMachine(ProcessCpuMeter meter, int lanes, MemoryPlan memory,
        Func<LaneCount>? laneCount = null)
    {
        if (memory.ColdBytes <= 0)
        {
            return new(
                MachineShare * Environment.ProcessorCount,
                meter.SampleCores,
                memory.BudgetBytes,
                meter.ProjectedBytes,
                lanes,
                () => Task.Delay(DefaultInterval));
        }

        // The cold phase starts before the lanes do, so a lane not yet started still counts, at its planned size:
        // otherwise the runs admitted before it started would leave it no room (#609). A fresh worker's try is held
        // only where the lanes don't fit at their expected size (#626): elsewhere it holds what a lane between mutants
        // does, and a reading would only slow the probes.
        ColdAdmission? gate = null;
        gate = new(
            MachineShare * Environment.ProcessorCount,
            meter.SampleCores,
            memory.BudgetBytes,
            () => meter.ProjectedBytes(memory.WarmFloor, memory.ColdBytes, () => gate!.UnstartedLanes,
                memory.LaneBytes, () => gate!.Active, () => gate!.FreshActive),
            lanes,
            () => Task.Delay(DefaultInterval),
            memory.LimitBytes,
            lanes,
            laneCount,
            memory.Heavy
                ? () => meter.ProjectedBytes(memory.WarmFloor, memory.ColdBytes, () => gate!.UnstartedLanes,
                    memory.LaneBytes, () => gate!.Active, () => gate!.FreshActive, nextWarm: true)
                : null);
        return gate;
    }

    /// <summary>The sweep's lanes a projection makes room for: those without a worker, because they haven't started
    /// one yet or are between a retired one and its replacement, until the sweep ends. A lane with a worker counts as
    /// the process it is, and so does one that has ended. A lane grown past the plan reserves nothing until it
    /// starts, since growth only adds one that fits, but keeps its room between workers like any other.</summary>
    public int UnstartedLanes => warmFinished ? 0
        : lanes?.Invoke() is { } now ? Math.Max(0, plannedLanes - now.Started) + now.BetweenWorkers
            : plannedLanes;

    /// <summary>The warm sweep and any audit are done: no warm budget is left for cold runs to disturb.</summary>
    public void WarmFinished() => warmFinished = true;

    /// <summary>Waits until a cold run may start. Pair each call with <see cref="Finished"/>.</summary>
    /// <returns>Where the wait went, for the run trace. Only ever taken from the readings the decision
    /// makes: <see cref="ProcessCpuMeter.SampleCores"/> resets its window, so another reading would move
    /// the next decision, and the CPU check only runs when memory has room.</returns>
    public async Task<AdmissionWait> AdmitAsync(CancellationToken abort)
    {
        var started = Stopwatch.GetTimestamp();
        await turn.WaitAsync(CancellationToken.None);
        var turnWait = Stopwatch.GetElapsedTime(started);
        TimeSpan cpuWait = default, memoryWait = default;
        try
        {
            var entered = false;
            while (!abort.IsCancellationRequested)
            {
                if (Volatile.Read(ref active) == 0)
                {
                    // The one run that always proceeds, held only by a known limit and only while the sweep runs
                    // (#609), or a fresh worker's try holds memory it will give back (#626). Checked here on every
                    // pass, so a run that waited behind others is held too once they end.
                    if (entered = EnterIf(() => limitBytes == long.MaxValue || warmFinished && FreshActive == 0
                            || projectedBytes() < limitBytes, ref active))
                    {
                        break;
                    }

                    var heldAt = Stopwatch.GetTimestamp();
                    await pause();
                    memoryWait += Stopwatch.GetElapsedTime(heldAt);
                    continue;
                }

                if (entered = EnterIf(() => warmFinished && HasMemoryRoom(), ref active))
                {
                    break;
                }

                var pausedAt = Stopwatch.GetTimestamp();
                await pause();
                var room = false;
                if (entered = EnterIf(() => (room = HasMemoryRoom()) && (warmFinished || coresInUse() < budgetCores),
                        ref active))
                {
                    break;
                }

                if (room)
                {
                    cpuWait += Stopwatch.GetElapsedTime(pausedAt);
                }
                else
                {
                    memoryWait += Stopwatch.GetElapsedTime(pausedAt);
                }
            }

            if (!entered)
            {
                Interlocked.Increment(ref active);
            }
        }
        finally
        {
            turn.Release();
        }

        return new AdmissionWait(turnWait, cpuWait, memoryWait);
    }

    /// <summary>Counts one more run in <paramref name="count"/> if <paramref name="fits"/>, as one step: a cold run
    /// and a fresh worker's try are admitted on turns of their own, and both reading the same room before either
    /// counted would let both into it (#626).</summary>
    private bool EnterIf(Func<bool> fits, ref int count)
    {
        lock (decide)
        {
            if (!fits())
            {
                return false;
            }

            Interlocked.Increment(ref count);
            return true;
        }
    }

    public void Finished() => Interlocked.Decrement(ref active);

    /// <summary>Waits until a fresh worker's try at a cold mutant may start (#626): at once, unless the gate holds tries
    /// to the limit (<c>freshProjectedBytes</c>); then until one more warm process of the lane's size fits under it.
    /// A try goes whatever the reading once the sweep has ended and nothing else is running, since nothing else will
    /// free memory. Pair each call with <see cref="FreshFinished"/>.</summary>
    /// <returns>How long memory held it.</returns>
    public async Task<TimeSpan> AdmitFreshAsync(CancellationToken abort)
    {
        if (freshProjectedBytes is null)
        {
            Interlocked.Increment(ref freshActive);
            return default;
        }

        // One at a time, as cold runs are: tries waiting together would all read the same room and start together.
        // Timed from before the turn: a try queued behind one waiting for memory waited for memory too.
        var started = Stopwatch.GetTimestamp();
        await freshTurn.WaitAsync(abort);
        try
        {
            while (true)
            {
                abort.ThrowIfCancellationRequested();
                if (EnterIf(() => freshProjectedBytes() < limitBytes || warmFinished && FreshActive == 0 && Active == 0,
                        ref freshActive))
                {
                    break;
                }

                await pause();
            }
        }
        finally
        {
            freshTurn.Release();
        }

        return Stopwatch.GetElapsedTime(started);
    }

    public void FreshFinished() => Interlocked.Decrement(ref freshActive);

    /// <summary>Fresh workers' tries admitted and not yet finished: each holds a warm process's room between its
    /// workers too.</summary>
    public int FreshActive => Volatile.Read(ref freshActive);

    /// <summary>Cold runs admitted and not yet finished, including those past the memory-free ones.</summary>
    public int Active => Volatile.Read(ref active);

    private bool HasMemoryRoom()
    {
        var free = Volatile.Read(ref active) < memoryFreeRuns;
        return free && limitBytes == long.MaxValue || projectedBytes() < (free ? limitBytes : budgetBytes);
    }
}

/// <summary>A sweep's lanes as cold admission reserves for them: how many have started a worker, and how many of
/// those are between a retired worker and its replacement.</summary>
internal readonly record struct LaneCount(int Started, int BetweenWorkers);

/// <summary>Where one cold run's admission spent its time: behind other runs waiting their turn, and over
/// the CPU or memory budget.</summary>
internal readonly record struct AdmissionWait(TimeSpan Turn, TimeSpan Cpu, TimeSpan Memory)
{
    /// <summary>Whichever held this run up most, counting the wait for a slot before admission.</summary>
    public string LimitedBy(TimeSpan slotWait)
    {
        var worst = new[] { (slotWait, "slot"), (Turn, "turn"), (Cpu, "cpu"), (Memory, "memory") }.MaxBy(w => w.Item1);
        return worst.Item1 >= TimeSpan.FromMilliseconds(1) ? worst.Item2 : "none";
    }
}

/// <summary>
/// CPU and memory used by the run's own test processes. Own processes rather than the whole machine
/// because <see cref="Process"/> reads both on every OS mutato ships for, where system-wide figures
/// need a different source on each. It therefore can't see other load on the box, or a child a test
/// process spawns. A process that exits between two readings drops out, so a CPU reading can run
/// slightly low.
/// </summary>
internal sealed class ProcessCpuMeter
{
    private readonly ConcurrentDictionary<Process, TimeSpan> seen = new();
    private readonly ConcurrentDictionary<Process, bool> cold = new();
    private readonly ConcurrentDictionary<Process, bool> freshTry = new();
    // A try's control worker is retired and its mutant's worker tracked one after the other: a projection reads every
    // tag in one step under this, so it sees the try in one of them or neither, never the retired control alone
    // beside a reservation already cancelled by it (#626).
    private readonly Lock tags = new();
    private long lastSampleAt = Stopwatch.GetTimestamp();
    private long largestColdBytes;

    /// <summary>How often a cold run's peak is read while it runs.</summary>
    public static readonly TimeSpan ColdPeakInterval = TimeSpan.FromMilliseconds(250);

    /// <param name="cold">A cold run: it runs the whole suite, so a projection counts it at the largest a cold run
    /// grows, and its peak is read for as long as it runs. Anything else (a lane, a fresh worker) counts at what it
    /// holds.</param>
    /// <param name="freshTry">A fresh worker trying a cold mutant's likely killer (#626): it counts as a warm process,
    /// and is what stands for one of the tries cold admission let through.</param>
    public void Track(Process process, bool cold = false, bool freshTry = false)
    {
        if (TryCpu(process) is { } cpu)
        {
            lock (tags)
            {
                seen[process] = cpu;
                this.cold[process] = cold;
                this.freshTry[process] = freshTry;
            }

            if (cold)
            {
                _ = WatchColdPeakAsync(process);
            }
        }
    }

    /// <summary>A fresh try's worker is being killed: until it exits it still counts at what it holds, but no longer
    /// stands for an admitted try, since the kill doesn't wait for the exit and a try admitted meanwhile must keep
    /// its own room (#626).</summary>
    public void Retire(Process process)
    {
        lock (tags)
        {
            freshTry.TryUpdate(process, false, true);
        }
    }

    /// <summary>The most any cold run has held. Read on its own clock, not only when an admission waits: a run's
    /// one cold mutant is admitted without a reading, and the history keeps this as the next run's cold size.
    /// </summary>
    public long LargestColdBytes => Interlocked.Read(ref largestColdBytes);

    /// <summary>The peak is the kernel's high-water mark, so reading it every <see cref="ColdPeakInterval"/> until
    /// the process exits misses only what it grew in its last interval.</summary>
    private async Task WatchColdPeakAsync(Process process)
    {
        while (TryWorkingSet(process, peak: true) is { } bytes)
        {
            RaiseLargestCold(bytes.Peak);
            await Task.Delay(ColdPeakInterval);
        }
    }

    private void RaiseLargestCold(long bytes)
    {
        var was = Interlocked.Read(ref largestColdBytes);
        while (bytes > was && Interlocked.CompareExchange(ref largestColdBytes, bytes, was) is var now && now != was)
        {
            was = now;
        }
    }

    /// <summary>Cores in use, averaged since the previous call.</summary>
    public double SampleCores()
    {
        var used = TimeSpan.Zero;
        foreach (var (process, before) in seen)
        {
            if (TryCpu(process) is { } now)
            {
                used += now - before;
                seen[process] = now;
            }
            else
            {
                lock (tags)
                {
                    seen.TryRemove(process, out _);
                    cold.TryRemove(process, out _);
                    freshTry.TryRemove(process, out _);
                }
            }
        }

        var at = Stopwatch.GetTimestamp();
        var wall = Stopwatch.GetElapsedTime(lastSampleAt, at);
        lastSampleAt = at;
        return wall > TimeSpan.Zero ? used / wall : 0;
    }

    /// <summary>The largest of the run's processes now alive.</summary>
    public long LargestBytes() => seen.Keys.Select(p => TryWorkingSet(p) ?? 0).DefaultIfEmpty(0).Max();

    /// <summary>
    /// The memory the run would use with one more process, as <see cref="MemoryProjection"/> counts it: this process,
    /// each lane at what it holds or <paramref name="warmFloor"/>, each cold run at the largest of <paramref
    /// name="coldBytes"/> and what any cold run has held, and each of <paramref name="unstartedLanes"/> at <paramref
    /// name="laneBytes"/>. The one more is a cold run, or with <paramref name="nextWarm"/> a warm process: a fresh
    /// worker's try (#626).
    /// </summary>
    /// <remarks>The lanes are read on both sides of the process readings and the larger taken: a lane that retires
    /// or starts its replacement while they are read would otherwise drop out of both. Likewise each of <paramref
    /// name="admittedCold"/> without a live tracked process counts at <paramref name="coldBytes"/>: a run is admitted
    /// before its process starts, and between its bailing pass and the confirmation it holds no process at all. Each of
    /// <paramref name="admittedFresh"/> without a live fresh worker counts at <paramref name="warmFloor"/> for the same
    /// reasons: a try starts its worker after admission, and its control and its run are two workers one after the
    /// other.</remarks>
    public long ProjectedBytes(long warmFloor, long coldBytes, Func<int>? unstartedLanes = null, long laneBytes = 0,
        Func<int>? admittedCold = null, Func<int>? admittedFresh = null, bool nextWarm = false)
    {
        var admittedBefore = admittedCold?.Invoke() ?? 0;
        var freshBefore = admittedFresh?.Invoke() ?? 0;
        var lanesBefore = unstartedLanes?.Invoke() ?? 0;
        var readings = new List<(bool Cold, long Current, long Peak)>();
        var liveFresh = 0;
        (Process Process, bool Cold, bool Fresh)[] tagged;
        lock (tags)
        {
            tagged = [.. seen.Keys.Select(p => (p, cold.GetValueOrDefault(p), freshTry.GetValueOrDefault(p)))];
        }

        foreach (var (process, isCold, isFresh) in tagged)
        {
            if (TryWorkingSet(process, peak: isCold) is { } bytes)
            {
                readings.Add((isCold, bytes.Current, bytes.Peak));
                if (isCold)
                {
                    RaiseLargestCold(bytes.Peak);
                }
                else if (isFresh)
                {
                    liveFresh++;
                }
            }
        }

        var untracked = Math.Max(admittedBefore, admittedCold?.Invoke() ?? 0) - readings.Count(r => r.Cold);
        for (var i = 0; i < untracked; i++)
        {
            readings.Add((true, 0, 0));
        }

        var untrackedFresh = Math.Max(freshBefore, admittedFresh?.Invoke() ?? 0) - liveFresh;
        for (var i = 0; i < untrackedFresh; i++)
        {
            readings.Add((false, 0, 0));
        }

        return MemoryProjection.Project(Environment.WorkingSet, readings, warmFloor,
            Math.Max(coldBytes, LargestColdBytes), Math.Max(lanesBefore, unstartedLanes?.Invoke() ?? 0), laneBytes,
            nextWarm);
    }

    /// <summary>
    /// The memory the run would use with one more process, if each grew to the largest so far: the fallback for a run
    /// whose coverage pass gave no size. The largest, not the mean, because a cold run just started is still small:
    /// averaging it in would let a burst of them through before any had grown.
    /// </summary>
    public long ProjectedBytes()
    {
        long largest = 0;
        var alive = 0;
        foreach (var process in seen.Keys)
        {
            if (TryWorkingSet(process) is { } bytes)
            {
                largest = Math.Max(largest, bytes);
                alive++;
            }
        }

        return largest * (alive + 1);
    }

    private static long? TryWorkingSet(Process process) => TryWorkingSet(process, peak: false)?.Current;

    /// <summary>
    /// What <paramref name="process"/> holds now, and the most it has held. Every read of a tracked process goes
    /// through <see cref="Read{T}"/>: <c>Refresh()</c> drops the cached state a property getter has just made sure of,
    /// so a refresh on one thread (the cold-peak watcher, a lane's <c>Usage()</c>) between another's check and read
    /// would throw from the getter.
    /// </summary>
    private static (long Current, long Peak)? TryWorkingSet(Process process, bool peak)
    {
        try
        {
            return Read(process, () =>
            {
                if (process.HasExited)
                {
                    return ((long, long)?)null;
                }

                process.Refresh();
                var current = process.WorkingSet64;
                return (current, peak ? Math.Max(current, process.PeakWorkingSet64) : current);
            });
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException)
        {
            // Exited or disposed between the check and the read.
            return null;
        }
    }

    private static TimeSpan? TryCpu(Process process)
    {
        try
        {
            return Read(process, () => process.HasExited ? (TimeSpan?)null : process.TotalProcessorTime);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException)
        {
            // Exited or disposed between the check and the read.
            return null;
        }
    }

    /// <summary>Reads <paramref name="process"/> under its own lock, which every reader of a run's test process takes
    /// (<see cref="Worker.Usage"/> too), so no <c>Refresh()</c> lands inside another thread's read.</summary>
    internal static T Read<T>(Process process, Func<T> read)
    {
        lock (process)
        {
            return read();
        }
    }
}
