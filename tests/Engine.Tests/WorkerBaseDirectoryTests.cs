namespace Engine.Tests;

/// <summary>
/// The warm worker runs in-process as `dotnet exec Mutato.Cli.dll --worker`, so
/// AppContext.BaseDirectory and the cwd default to MUTATO's bin dir, not the test output
/// dir. WorkerEntry repoints both at the test dir so in-process tests behave like a normal
/// `dotnet test` — without it, any test that resolves files relative to its base directory
/// fails with NO mutant active (baseline red). The real-world trigger was ASP.NET
/// MvcTesting (WebApplicationFactory) on JasperFx/alba, which loads a referenced app's
/// &lt;App&gt;.deps.json from AppContext.BaseDirectory and hard-fails when it's the wrong
/// folder. This fixture reproduces the invariant with a marker file copied only into the
/// test output dir; revert the WorkerEntry fix and the baseline goes red.
/// </summary>
[NotInParallel("fixture:BaseDirectory")]
public class WorkerBaseDirectoryTests
{
    [Test]
    public async Task In_process_worker_runs_with_base_directory_at_the_test_output_dir()
    {
        Harness.CleanFixture("BaseDirectory");
        var fx = Harness.Fixture("BaseDirectory");
        var scratch = Harness.ScratchDir("worker-base-directory");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("BaseDirectory",
            "--project", Path.Combine(fx, "BaseDirectory", "BaseDirectory.csproj"),
            "--tests-project", Path.Combine(fx, "BaseDirectory.Tests", "BaseDirectory.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        // A green baseline is the whole point: the base-directory-sensitive guard test in
        // the fixture passes only when the worker's AppContext.BaseDirectory is the test
        // output dir. With the fix reverted this line fails (baseline NOT green -> exit 1).
        await Assert.That(r.StdOut).Contains("baseline green");
        // Survivors exist by design (Scale is unpinned) and still exit 0 (#394).
        await Assert
            .That(r.ExitCode == 0)
            .IsTrue()
            .Because($"expected exit 0 (completed; survivors are not a failure), got {r.ExitCode}:\n" + r.Merged);

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) =>
            rows.Single(m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed"); // Add is pinned
        await Assert.That(StatusOf("n / 2")).IsEqualTo("Survived"); // Scale is not
    }
}
