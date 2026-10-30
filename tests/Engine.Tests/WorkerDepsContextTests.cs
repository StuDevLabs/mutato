namespace Engine.Tests;

/// <summary>
/// The dotnet host records MUTATO's own deps.json in APP_CONTEXT_DEPS_FILES, and
/// Microsoft.Extensions.DependencyModel resolves DependencyContext.Load(GetEntryAssembly())
/// from that list — so a suite that scans the application's dependency graph for its own
/// assemblies sees mutato's graph instead and finds nothing, failing with NO mutant active
/// (baseline red). A real testhost launch gets the TEST project's deps.json as the
/// application deps (`dotnet exec --depsfile tests.deps.json ... testhost.dll`);
/// WorkerEntry hands the in-process host the same view. Real-world trigger:
/// CarterCommunity/Carter's DependencyContextAssemblyCatalog (assembly-scanned
/// module/validator/negotiator registration), streak run 3 (wayfinder #92). Revert the
/// WorkerEntry APP_CONTEXT_DEPS_FILES fix and the baseline goes red.
/// </summary>
[NotInParallel("fixture:DepsContextScan")]
public class WorkerDepsContextTests
{
    [Test]
    public async Task In_process_worker_presents_the_tests_deps_json_as_the_application_deps()
    {
        Harness.CleanFixture("DepsContextScan");
        var fx = Harness.Fixture("DepsContextScan");
        var scratch = Harness.ScratchDir("worker-deps-context");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("DepsContextScan",
            "--project", Path.Combine(fx, "DepsContextScan", "DepsContextScan.csproj"),
            "--tests-project", Path.Combine(fx, "DepsContextScan.Tests", "DepsContextScan.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        // A green baseline is the whole point: the deps-context guard test in the fixture
        // passes only when the worker presents the test project's deps.json as the
        // application deps. With the fix reverted this line fails (baseline NOT green).
        await Assert.That(r.StdOut).Contains("baseline green");
        // Survivors exist by design (Scale is unpinned) and still exit 0 (#394).
        await Assert
            .That(r.ExitCode == 0)
            .IsTrue()
            .Because($"expected exit 0 (completed; survivors are not a failure), got {r.ExitCode}:\n" + r.Merged);

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) =>
            rows.Single(m => m.File == "Scanner.cs" && m.Replacement == replacement).Status;

        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed"); // Add is pinned
        await Assert.That(StatusOf("n / 2")).IsEqualTo("Survived"); // Scale is not
    }
}
