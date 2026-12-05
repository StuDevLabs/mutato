namespace Engine.Tests;

/// <summary>
/// AppContext.BaseDirectory and the cwd must be the test output dir in the warm worker, as under `dotnet test`: any test
/// that resolves files relative to its base directory otherwise fails with NO mutant active (baseline red). The
/// real-world trigger was ASP.NET MvcTesting (WebApplicationFactory) on JasperFx/alba, which loads a referenced app's
/// &lt;App&gt;.deps.json from AppContext.BaseDirectory, back when the worker was `dotnet exec Mutato.Cli.dll` and had
/// to repoint it. The worker is now the suite's own app, so both are the test dir by construction. This fixture pins
/// the invariant with a marker file copied only into the test output dir.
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
            "--test-project", Path.Combine(fx, "BaseDirectory.Tests", "BaseDirectory.Tests.csproj"),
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
