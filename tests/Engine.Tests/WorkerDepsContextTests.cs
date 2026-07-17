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
public class WorkerDepsContextTests
{
    [Fact]
    public void In_process_worker_presents_the_tests_deps_json_as_the_application_deps()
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

        Assert.False(r.TimedOut, "mutato timed out:\n" + r.Merged);
        // A green baseline is the whole point: the deps-context guard test in the fixture
        // passes only when the worker presents the test project's deps.json as the
        // application deps. With the fix reverted this line fails (baseline NOT green).
        Assert.Contains("baseline green", r.StdOut);
        // Survivors exist by design (Scale is unpinned) -> exit 2.
        Assert.True(r.ExitCode == 2, $"expected exit 2 (survivors), got {r.ExitCode}:\n" + r.Merged);

        var rows = Harness.ParseReport(report);
        string StatusOf(string replacement) =>
            Assert.Single(rows, m => m.File == "Scanner.cs" && m.Replacement == replacement).Status;

        Assert.Equal("Killed", StatusOf("a - b"));   // Add is pinned
        Assert.Equal("Survived", StatusOf("n / 2"));  // Scale is not
    }
}
