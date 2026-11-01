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
[NotInParallel("fixture:StartupCoverage")]
public class StartupCoverageTests
{
    [Test]
    public async Task Sentinel_covered_mutants_run_cold_and_score_honestly()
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

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(File.Exists(report))
            .IsTrue()
            .Because("mutato produced no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green");

        // The reroute is surfaced (both mutants ran cold) ...
        await Assert.That(r.StdOut).Contains("covered outside any test context");
        // ... and the passed-count gate had nothing left to guess about.
        await Assert.That(r.StdOut).DoesNotContain("under-ran");

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) =>
            rows.Single(m => m.File == "Startup.cs" && m.Replacement == replacement).Status;

        // Asserted startup value: the cold full-suite run fails -> observed kill.
        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed");
        // Unpinned startup value: the cold run stays green -> an honest survivor. Pre-fix
        // this was scored Killed on no evidence — the assertion that reverts the reroute.
        await Assert.That(StatusOf("n - 1")).IsEqualTo("Survived");

        // Also hit by a named test (#387): tried warm first, and a cold run only for a survivor.
        var nodes = Harness.ReportMutantNodes(report);

        string ReasonOf(string replacement) =>
            nodes.Single(m => m["replacement"]!.GetValue<string>() == replacement)["statusReason"]!.GetValue<string>();

        // A named test fails on it warm: an observed kill that needed no cold run.
        await Assert.That(StatusOf("x / 2")).IsEqualTo("Killed");
        await Assert.That(ReasonOf("x / 2")).StartsWith("warm lane");
        // The named test passes and only the startup value is pinned. Keeping the warm reading
        // would make this a false survivor, so it has to reach the cold run.
        await Assert.That(StatusOf("x - 10")).IsEqualTo("Killed");
        await Assert.That(ReasonOf("x - 10")).StartsWith("cold one-shot (covered outside any test context)");
        // Pinned nowhere: green warm, green cold, an honest survivor decided by the cold run.
        await Assert.That(StatusOf("x - 5")).IsEqualTo("Survived");
        await Assert.That(ReasonOf("x - 5")).StartsWith("cold one-shot (covered outside any test context)");
        await Assert.That(r.StdOut).Contains("6 mutant(s) also hit outside any test ran warm first: 2 killed there, 4 went on to a cold");

        // A survivor exists; with no break threshold the run still exits 0 (#394).
        await Assert.That(r.ExitCode).IsEqualTo(0);
    }
}
