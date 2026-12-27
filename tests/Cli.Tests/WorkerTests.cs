using System.Diagnostics;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>What a <see cref="Worker"/> says of a run when its process dies around it. A shell script stands in for the
/// process, saying the lines a worker would.</summary>
public class WorkerTests
{
    private static readonly RunCommand Next = new(2, 1_000, 1_000, 0, [("T.Passes", 1_000)]);

    private static async Task<(Worker Worker, Process Process)> AnsweredOneRunAsync(string then)
    {
        var process = Process.Start(new ProcessStartInfo("sh")
        {
            ArgumentList = { "-c", $"read -r run; echo 'PRG 1'; echo 'RES 1 1 0 0 0'; {then}" },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        var worker = new Worker(process, Task.FromResult(""), prg: true, testCount: 1, TimeProvider.System);
        var first = await worker.RunAsync(Next with { MutantId = 1 }, setUpMs: 0);
        await Assert.That(first is { Answer.Passed: 1, Sent: true, TestStarted: true }).IsTrue();
        return (worker, process);
    }

    [Test]
    public async Task A_run_a_dead_worker_never_took_says_nothing_of_the_run_before_it()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (worker, process) = await AnsweredOneRunAsync(then: "exit 134");
        using var _ = process;
        await process.WaitForExitAsync();

        var run = await worker.RunAsync(Next, setUpMs: 0);

        await Assert.That(run).IsEqualTo(new WorkerRun(null, Sent: false));
        await Assert.That(worker.ExitCodeWithin(0)).IsEqualTo(134);
    }

    [Test]
    public async Task A_run_the_worker_took_and_died_before_starting_a_test_of_says_none_started()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (worker, process) = await AnsweredOneRunAsync(then: "read -r run; exit 134");
        using var _ = process;

        var run = await worker.RunAsync(Next, setUpMs: 0);

        await Assert.That(run is { Answer: null, Sent: true, TestStarted: false, EndedIdle: true }).IsTrue();
        await Assert.That(worker.ExitCodeWithin(5_000)).IsEqualTo(134);
    }
}
