namespace Engine.Tests;

/// <summary>
/// Swashbuckle (#123) — sentinel-covered mutants run cold, not guessed. Code that executes
/// only during fixture construction / app startup records coverage under the "*" process
/// sentinel (no ambient test case — the exact shape of WebApplicationFactory/TestServer
/// suites, where Swagger registration and middleware code runs at host boot). "*" is not a
/// test uid: a warm host matches nothing, runs zero tests, and the passed-count gate can
/// only guess — on Swashbuckle it scored 21/30 mutants Killed on no evidence. The engine
/// must reroute "*"-covered mutants to the cold phase (full suite, fresh process), where
/// startup re-executes and the verdict is observed: an asserted startup value kills its
/// mutant, an unpinned one is an HONEST survivor. Revert the reroute and the survivor
/// flips to Killed (a gate guess) behind the test-id-drift note.
/// </summary>
public class StartupCoverageTests
{
    [Fact]
    public void Sentinel_covered_mutants_run_cold_and_score_honestly()
    {
        Harness.CleanFixture("StartupCoverage");
        var fx = Harness.Fixture("StartupCoverage");
        var scratch = Harness.ScratchDir("startup-coverage");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("StartupCoverage",
            "--project", Path.Combine(fx, "StartupCoverage", "StartupCoverage.csproj"),
            "--tests-project", Path.Combine(fx, "StartupCoverage.Tests", "StartupCoverage.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        Assert.False(r.TimedOut, "mutato timed out:\n" + r.Merged);
        Assert.True(File.Exists(report), "mutato produced no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);
        Assert.Contains("baseline green", r.StdOut);

        // The reroute is surfaced (both mutants ran cold) ...
        Assert.Contains("covered outside any test context", r.StdOut);
        // ... and the passed-count gate had nothing left to guess about.
        Assert.DoesNotContain("under-ran", r.StdOut);

        var rows = Harness.ParseReport(report);
        string StatusOf(string replacement) =>
            Assert.Single(rows, m => m.File == "Startup.cs" && m.Replacement == replacement).Status;

        // Asserted startup value: the cold full-suite run fails -> observed kill.
        Assert.Equal("Killed", StatusOf("a - b"));
        // Unpinned startup value: the cold run stays green -> an honest survivor. Pre-fix
        // this was scored Killed on no evidence — the assertion that reverts the reroute.
        Assert.Equal("Survived", StatusOf("n - 1"));

        // A survivor exists -> the exit-code contract says 2.
        Assert.Equal(2, r.ExitCode);
    }
}
