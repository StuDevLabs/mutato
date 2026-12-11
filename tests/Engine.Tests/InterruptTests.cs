using System.Diagnostics;

namespace Engine.Tests;

/// <summary>
/// A SIGINT sent to mutato's process alone (<c>kill -INT</c>, or <c>timeout --signal=INT</c> in CI) while the coverage
/// pass runs a test that never ends. The run must stop then, with 130 and no worker left behind, rather than wait for
/// the pass's silence limit and score. Run twice: as a terminal starts mutato, and as a shell without job control
/// starts <c>mutato … &amp;</c>, with SIGINT ignored, which .NET would otherwise keep ignoring.
/// </summary>
public class InterruptTests
{
    [Test]
    [Arguments("default", false)]
    [Arguments("inherited-ignore", true)]
    public async Task A_SIGINT_during_the_coverage_pass_stops_the_run_with_130(string name, bool startIgnored)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.Test("SIGINT, kill and /bin/sh are POSIX");
        }
        var scratch = Harness.ScratchDir("interrupt-" + name);
        var pidFile = Path.Combine(scratch, "worker.pid");
        var fx = Harness.CopyFixture("HungTest", "interrupt-" + name + "-fixture");
        List<string> argv =
        [
            "exec", Harness.MutateDll,
            "--project", Path.Combine(fx, "HungTest", "HungTest.csproj"),
            "--test-project", Path.Combine(fx, "HungTest.Tests", "HungTest.Tests.csproj"),
            "--workers", "1", "--plain", "--no-history",
        ];
        // `trap '' INT` sets SIGINT to ignored, and exec keeps it so: what the shell does for a background job.
        var (exe, args) = startIgnored
            ? ("/bin/sh", (List<string>)["-c", "trap '' INT; exec \"$0\" \"$@\"", "dotnet", .. argv])
            : ("dotnet", argv);

        Stopwatch? sinceSignal = null;
        var signalled = Task.CompletedTask;
        var r = Harness.Run(exe, args, fx, timeoutSec: 420,
            new Dictionary<string, string>
            {
                // The coverage pass's first run of the test hangs: the pass never ends by itself.
                ["HUNG_TEST_ON_RUN"] = "1",
                ["HUNG_TEST_PID_FILE"] = pidFile,
            },
            started: p => signalled = Task.Run(async () =>
            {
                var waiting = Stopwatch.StartNew();
                while (!File.Exists(pidFile) && !p.HasExited && waiting.Elapsed < TimeSpan.FromMinutes(5))
                {
                    await Task.Delay(100);
                }
                if (p.HasExited)
                {
                    return;
                }
                sinceSignal = Stopwatch.StartNew();
                using var kill = Process.Start("kill", ["-INT", p.Id.ToString()])!;
                await kill.WaitForExitAsync();
            }));
        await signalled;
        var stoppedIn = sinceSignal?.Elapsed;

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(stoppedIn).IsNotNull().Because("the coverage pass never reached the hung test:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(130).Because(r.Merged);
        await Assert.That(r.Merged).Contains("aborted (Ctrl-C) during the coverage pass");
        await Assert.That(r.Merged).DoesNotContain("coverage pass hung");
        await Assert.That(r.Merged).DoesNotContain("coverage pass crashed");
        // Well under the pass's silence limit (minutes), which is what the run waited for before.
        await Assert.That(stoppedIn!.Value).IsLessThan(TimeSpan.FromSeconds(30)).Because(r.Merged);
        await HungTestTests.AssertWorkerGone(pidFile, r.Merged);
    }
}
