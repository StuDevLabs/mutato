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
/// One cold run may always proceed, so cold can't starve however busy the sweep gets, and the gate
/// opens for good when the warm sweep ends. It decides only when a run starts. A cold verdict comes
/// from its own fresh process, so the order can't change it.
/// </para>
/// </summary>
internal sealed class ColdAdmission
{
    /// <summary>The share of the machine's logical CPUs the run may use before cold runs wait. Above
    /// the physical core count on an SMT machine, because 0.7 × 16 threads was the prototype that
    /// took Shouldly to 10 hard-kills while leaving Polly room to overlap.</summary>
    public const double MachineShare = 0.7;

    /// <summary>Long enough for a cold run just admitted to show up in the next reading.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(300);

    private readonly double budgetCores;
    private readonly Func<double> coresInUse;
    private readonly Func<Task> pause;
    // Admissions go through one at a time, so a burst of waiting runs can't all read the same idle
    // sample and start together.
    private readonly SemaphoreSlim turn = new(1);
    private int active;
    private volatile bool warmFinished;

    /// <param name="budgetCores">Cores in use above which cold runs wait.</param>
    /// <param name="coresInUse">Cores the run has used since the previous call.</param>
    /// <param name="pause">The wait between readings.</param>
    public ColdAdmission(double budgetCores, Func<double> coresInUse, Func<Task> pause)
    {
        this.budgetCores = budgetCores;
        this.coresInUse = coresInUse;
        this.pause = pause;
    }

    public static ColdAdmission ForMachine(ProcessCpuMeter meter) => new(
        MachineShare * Environment.ProcessorCount,
        meter.SampleCores,
        () => Task.Delay(DefaultInterval));

    /// <summary>The warm sweep and any audit are done: nothing is left for cold runs to disturb.</summary>
    public void WarmFinished() => warmFinished = true;

    /// <summary>Waits until a cold run may start. Pair each call with <see cref="Finished"/>.</summary>
    public async Task AdmitAsync(CancellationToken abort)
    {
        await turn.WaitAsync(CancellationToken.None);
        try
        {
            while (!warmFinished && !abort.IsCancellationRequested && Volatile.Read(ref active) > 0)
            {
                await pause();
                if (coresInUse() < budgetCores)
                {
                    break;
                }
            }

            Interlocked.Increment(ref active);
        }
        finally
        {
            turn.Release();
        }
    }

    public void Finished() => Interlocked.Decrement(ref active);
}

/// <summary>
/// CPU used by the run's own test processes. Own processes rather than the whole machine because
/// <see cref="Process.TotalProcessorTime"/> works on every OS mutato ships for, where system-wide
/// CPU needs a different source on each. It therefore can't see other load on the box. A process
/// that exits between two readings drops out, so a reading can run slightly low.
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
