using System.Diagnostics;
using Mutato.Cli;

namespace Cli.Tests;

public class ColdAdmissionTests
{
    private static ColdAdmission Gate(Func<double> cores, Func<Task>? pause = null) =>
        new(budgetCores: 10, cores, pause ?? (() => Task.CompletedTask));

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
        var gate = Gate(() =>
        {
            taken++;
            return readings.Dequeue();
        });
        await gate.AdmitAsync(CancellationToken.None);

        await gate.AdmitAsync(CancellationToken.None);

        await Assert.That(taken).IsEqualTo(3);
    }

    [Test]
    public async Task Idle_cpu_admits_a_run_alongside_one_already_going()
    {
        var gate = Gate(() => 3); // Polly's shape: lanes parked on hangs, the box mostly idle

        await gate.AdmitAsync(CancellationToken.None);
        var second = gate.AdmitAsync(CancellationToken.None);

        await Assert.That(second.IsCompletedSuccessfully).IsTrue();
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
        var gate = Gate(() => 1000, () => Task.Delay(1));
        await gate.AdmitAsync(CancellationToken.None);
        var waiting = gate.AdmitAsync(CancellationToken.None);
        await Assert.That(waiting.IsCompleted).IsFalse();

        gate.WarmFinished();

        await waiting.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task After_warm_nothing_is_measured()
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
    public async Task Abort_releases_a_waiting_run()
    {
        using var abort = new CancellationTokenSource();
        var gate = Gate(() => 1000, () => Task.Delay(1));
        await gate.AdmitAsync(abort.Token);
        var waiting = gate.AdmitAsync(abort.Token);

        abort.Cancel();

        await waiting.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task Meter_reports_the_cpu_of_a_tracked_process()
    {
        var meter = new ProcessCpuMeter();
        meter.Track(Process.GetCurrentProcess());
        var until = Stopwatch.GetTimestamp() + (Stopwatch.Frequency / 5);
        while (Stopwatch.GetTimestamp() < until)
        {
            Thread.SpinWait(1000);
        }

        await Assert.That(meter.SampleCores()).IsGreaterThan(0);
    }

    [Test]
    public async Task Meter_drops_a_process_that_has_exited()
    {
        var meter = new ProcessCpuMeter();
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
}
