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
/// One cold run may always proceed, so cold can't starve however busy the sweep gets. The CPU reading
/// stops counting when the warm sweep ends, since no budget is left to disturb; memory keeps counting.
/// The gate decides only when a run starts. A cold verdict comes from its own fresh process, so the
/// order can't change it.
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
    private readonly Func<long> projectedBytes;
    private readonly int memoryFreeRuns;
    private readonly Func<Task> pause;
    // Admissions go through one at a time, so a burst of waiting runs can't all read the same idle
    // sample and start together.
    private readonly SemaphoreSlim turn = new(1);
    private int active;
    private volatile bool warmFinished;

    /// <param name="budgetCores">Cores in use above which cold runs wait.</param>
    /// <param name="coresInUse">Cores the run has used since the previous call.</param>
    /// <param name="budgetBytes">Projected memory above which cold runs wait.</param>
    /// <param name="projectedBytes">Memory the run is projected to use with one more process.</param>
    /// <param name="memoryFreeRuns">How many cold runs may go without looking at memory.</param>
    /// <param name="pause">The wait between readings.</param>
    public ColdAdmission(double budgetCores, Func<double> coresInUse, long budgetBytes, Func<long> projectedBytes,
        int memoryFreeRuns, Func<Task> pause)
    {
        this.budgetCores = budgetCores;
        this.coresInUse = coresInUse;
        this.budgetBytes = budgetBytes;
        this.projectedBytes = projectedBytes;
        this.memoryFreeRuns = memoryFreeRuns;
        this.pause = pause;
    }

    public static ColdAdmission ForMachine(ProcessCpuMeter meter, int lanes) => new(
        MachineShare * Environment.ProcessorCount,
        meter.SampleCores,
        // TotalAvailableMemoryBytes honours a container or cgroup limit, where physical memory wouldn't.
        (long)(MemoryShare * GC.GetGCMemoryInfo().TotalAvailableMemoryBytes),
        meter.ProjectedBytes,
        lanes,
        () => Task.Delay(DefaultInterval));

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
            while (!abort.IsCancellationRequested && Volatile.Read(ref active) > 0)
            {
                if (warmFinished && HasMemoryRoom())
                {
                    break;
                }

                var pausedAt = Stopwatch.GetTimestamp();
                await pause();
                var room = HasMemoryRoom();
                if (room && (warmFinished || coresInUse() < budgetCores))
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

            Interlocked.Increment(ref active);
        }
        finally
        {
            turn.Release();
        }

        return new AdmissionWait(turnWait, cpuWait, memoryWait);
    }

    public void Finished() => Interlocked.Decrement(ref active);

    /// <summary>Cold runs admitted and not yet finished, including those past the memory-free ones.</summary>
    public int Active => Volatile.Read(ref active);

    private bool HasMemoryRoom() =>
        Volatile.Read(ref active) < memoryFreeRuns || projectedBytes() < budgetBytes;
}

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
    private long lastSampleAt = Stopwatch.GetTimestamp();

    public void Track(Process process)
    {
        if (TryCpu(process) is { } cpu)
        {
            seen[process] = cpu;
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
                seen.TryRemove(process, out _);
            }
        }

        var at = Stopwatch.GetTimestamp();
        var wall = Stopwatch.GetElapsedTime(lastSampleAt, at);
        lastSampleAt = at;
        return wall > TimeSpan.Zero ? used / wall : 0;
    }

    /// <summary>
    /// The memory the run would use with one more process, if each grew to the largest so far. The
    /// largest, not the mean, because a cold run just started is still small: averaging it in would let
    /// a burst of them through before any had grown.
    /// </summary>
    /// <summary>The largest of the run's processes now alive.</summary>
    public long LargestBytes() => seen.Keys.Select(p => TryWorkingSet(p) ?? 0).DefaultIfEmpty(0).Max();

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

    private static long? TryWorkingSet(Process process)
    {
        try
        {
            if (process.HasExited)
            {
                return null;
            }

            process.Refresh();
            return process.WorkingSet64;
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
            return process.HasExited ? null : process.TotalProcessorTime;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException)
        {
            // Exited or disposed between the check and the read.
            return null;
        }
    }
}
