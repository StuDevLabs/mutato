using System.Diagnostics;
using Mutato.Cli;

namespace Cli.Tests;

public class ColdAdmissionTests
{
    private static readonly TimeSpan Pause = ColdAdmission.DefaultInterval;

    private static ColdAdmission Gate(Func<double> cores, TimeProvider? time = null, Func<long>? bytes = null,
        int memoryFreeRuns = 1) =>
        new(budgetCores: 10, cores, budgetBytes: 1000, bytes ?? (() => 0), memoryFreeRuns, time ?? new SteppedClock());

    [Test]
    public async Task First_run_starts_without_a_reading_so_cold_cannot_starve()
    {
        var readings = 0;
        var gate = Gate(() =>
        {
            readings++;
            return 1000;
        });

        await gate.AdmitAsync(CancellationToken.None);

        await Assert.That(readings).IsEqualTo(0);
    }

    [Test]
    public async Task Second_run_waits_while_the_cpu_is_over_budget()
    {
        var readings = new Queue<double>([16, 12, 9]);
        var taken = 0;
        var clock = new SteppedClock();
        var gate = Gate(() =>
        {
            taken++;
            return readings.Dequeue();
        }, clock);
        await gate.AdmitAsync(CancellationToken.None);

        var wait = await clock.Drive(gate.AdmitAsync(CancellationToken.None), Pause);

        await Assert.That(taken).IsEqualTo(3);
        await Assert.That(wait.Cpu).IsEqualTo(2 * Pause);
    }

    [Test]
    public async Task Idle_cpu_admits_a_run_alongside_one_already_going()
    {
        var clock = new SteppedClock();
        var gate = Gate(() => 3, clock); // lanes parked on hangs, the box mostly idle

        await gate.AdmitAsync(CancellationToken.None);
        var wait = await clock.Drive(gate.AdmitAsync(CancellationToken.None), Pause);

        // In on the first reading, one pause after it asked.
        await Assert.That(clock.Waits).IsEqualTo(1);
        await Assert.That(wait.Cpu + wait.Memory).IsEqualTo(TimeSpan.Zero);
    }

    [Test]
    public async Task A_finished_run_frees_the_always_allowed_slot()
    {
        var readings = 0;
        var gate = Gate(() =>
        {
            readings++;
            return 1000;
        });
        await gate.AdmitAsync(CancellationToken.None);

        gate.Finished();
        await gate.AdmitAsync(CancellationToken.None);

        await Assert.That(readings).IsEqualTo(0);
    }

    [Test]
    public async Task Warm_finishing_releases_a_waiting_run()
    {
        var clock = new SteppedClock();
        var gate = Gate(() => 1000, clock);
        await gate.AdmitAsync(CancellationToken.None);
        var waiting = gate.AdmitAsync(CancellationToken.None);
        await clock.NextWaitAsync();
        clock.Advance(Pause);
        await clock.NextWaitAsync();
        await Assert.That(waiting.IsCompleted).IsFalse();

        gate.WarmFinished();
        clock.Advance(Pause);

        await waiting.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task After_warm_the_cpu_is_not_measured()
    {
        var readings = 0;
        var gate = Gate(() =>
        {
            readings++;
            return 1000;
        });
        gate.WarmFinished();

        await gate.AdmitAsync(CancellationToken.None);
        await gate.AdmitAsync(CancellationToken.None);

        await Assert.That(readings).IsEqualTo(0);
    }

    [Test]
    public async Task Second_run_waits_for_memory_even_with_idle_cpu()
    {
        // 8 lanes stay under the CPU budget, and 16 cold runs on top fill 16 GB.
        var readings = new Queue<long>([2000, 1500, 900]);
        var clock = new SteppedClock();
        var gate = Gate(() => 3, clock, () => readings.Dequeue());
        await gate.AdmitAsync(CancellationToken.None);

        var wait = await clock.Drive(gate.AdmitAsync(CancellationToken.None), Pause);

        await Assert.That(readings.Count).IsEqualTo(0);
        await Assert.That(wait.Memory).IsEqualTo(2 * Pause);
    }

    [Test]
    public async Task After_warm_a_run_still_waits_for_memory()
    {
        var clock = new SteppedClock();
        var gate = Gate(() => 1000, clock, () => 2000);
        await gate.AdmitAsync(CancellationToken.None);
        gate.WarmFinished();

        var waiting = gate.AdmitAsync(CancellationToken.None);
        await clock.NextWaitAsync();
        clock.Advance(Pause);
        await clock.NextWaitAsync();
        await Assert.That(waiting.IsCompleted).IsFalse();

        gate.Finished();
        clock.Advance(Pause);
        await waiting.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task Runs_up_to_the_memory_free_count_ignore_memory()
    {
        var clock = new SteppedClock();
        var gate = Gate(() => 3, clock, () => 2000, memoryFreeRuns: 2);
        await gate.AdmitAsync(CancellationToken.None);
        await clock.Drive(gate.AdmitAsync(CancellationToken.None), Pause);

        var third = gate.AdmitAsync(CancellationToken.None);
        await clock.NextWaitAsync();
        clock.Advance(Pause);
        await clock.NextWaitAsync();

        await Assert.That(third.IsCompleted).IsFalse();
        gate.Finished();
        clock.Advance(Pause);
        await third.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task Memory_free_runs_still_wait_for_the_cpu()
    {
        var readings = new Queue<double>([16, 9]);
        var taken = 0;
        var clock = new SteppedClock();
        var gate = Gate(() =>
        {
            taken++;
            return readings.Dequeue();
        }, clock, memoryFreeRuns: 8);
        await gate.AdmitAsync(CancellationToken.None);

        await clock.Drive(gate.AdmitAsync(CancellationToken.None), Pause);

        await Assert.That(taken).IsEqualTo(2);
    }

    [Test]
    public async Task First_run_starts_however_full_memory_looks()
    {
        var gate = Gate(() => 3, bytes: () => 2000);

        var first = gate.AdmitAsync(CancellationToken.None);

        await Assert.That(first.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task Abort_releases_a_waiting_run()
    {
        using var abort = new CancellationTokenSource();
        var clock = new SteppedClock();
        var gate = Gate(() => 1000, clock);
        await gate.AdmitAsync(abort.Token);
        var waiting = gate.AdmitAsync(abort.Token);
        await clock.NextWaitAsync();

        abort.Cancel();
        clock.Advance(Pause);

        await waiting.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task Meter_reports_the_cpu_of_a_tracked_process()
    {
        var meter = new ProcessCpuMeter(TimeProvider.System);
        meter.Track(Process.GetCurrentProcess());
        var until = Stopwatch.GetTimestamp() + (Stopwatch.Frequency / 5);
        while (Stopwatch.GetTimestamp() < until)
        {
            Thread.SpinWait(1000);
        }

        await Assert.That(meter.SampleCores()).IsGreaterThan(0);
    }

    [Test]
    public async Task Meter_projects_one_more_process_at_the_size_of_the_largest()
    {
        var meter = new ProcessCpuMeter(TimeProvider.System);
        using var self = Process.GetCurrentProcess();
        meter.Track(self);

        self.Refresh();
        var size = self.WorkingSet64;
        var projected = meter.ProjectedBytes();

        await Assert.That(projected).IsGreaterThan(size);
        await Assert.That(projected).IsLessThan(size * 3);
    }

    [Test]
    public async Task Meter_projects_nothing_once_its_processes_have_exited()
    {
        var meter = new ProcessCpuMeter(TimeProvider.System);
        using var p = Process.Start(new ProcessStartInfo("dotnet", "--version")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        meter.Track(p);
        await p.WaitForExitAsync();

        await Assert.That(meter.ProjectedBytes()).IsEqualTo(0);
    }

    [Test]
    public async Task Meter_drops_a_process_that_has_exited()
    {
        var meter = new ProcessCpuMeter(TimeProvider.System);
        using var p = Process.Start(new ProcessStartInfo("dotnet", "--version")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        meter.Track(p);
        await p.WaitForExitAsync();

        await Assert.That(meter.SampleCores()).IsGreaterThanOrEqualTo(0);
        await Assert.That(meter.SampleCores()).IsEqualTo(0);
    }

    /// <summary>A CPU reading resets the meter's window, and memory short-circuits CPU, so saying why a
    /// run waited must not take a reading the decision didn't.</summary>
    [Test]
    public async Task Saying_where_the_wait_went_takes_no_reading_of_its_own()
    {
        int cpuReads = 0, memoryReads = 0;
        var clock = new SteppedClock();
        var cpu = new Queue<double>([99, 99, 0]);
        var memory = new Queue<long>([99, 0, 0, 0]);
        var gate = new ColdAdmission(
            budgetCores: 10,
            () =>
            {
                cpuReads++;
                return cpu.Dequeue();
            },
            budgetBytes: 10,
            () =>
            {
                memoryReads++;
                return memory.Dequeue();
            },
            memoryFreeRuns: 1,
            clock);

        await gate.AdmitAsync(CancellationToken.None);
        var wait = await clock.Drive(gate.AdmitAsync(CancellationToken.None), Pause);

        // Over memory (no CPU read), over CPU twice, then in: one pause and one memory read each time,
        // and a CPU read only where memory had room.
        await Assert.That(clock.Waits).IsEqualTo(4);
        await Assert.That(memoryReads).IsEqualTo(4);
        await Assert.That(cpuReads).IsEqualTo(3);
        await Assert.That(wait.Memory).IsEqualTo(Pause);
        await Assert.That(wait.Cpu).IsEqualTo(2 * Pause);
    }

    [Test]
    public async Task What_limited_a_run_is_whatever_it_waited_on_longest()
    {
        static TimeSpan ms(double value) => TimeSpan.FromMilliseconds(value);

        await Assert.That(RunTrace.LimitedBy(ms(0), ms(0), ms(0), ms(0))).IsEqualTo("none");
        await Assert.That(RunTrace.LimitedBy(ms(0), ms(1), ms(5), ms(2))).IsEqualTo("cpu");
        await Assert.That(RunTrace.LimitedBy(ms(0), ms(1), ms(5), ms(9))).IsEqualTo("memory");
        await Assert.That(RunTrace.LimitedBy(ms(20), ms(1), ms(5), ms(9))).IsEqualTo("slot");
    }
}
