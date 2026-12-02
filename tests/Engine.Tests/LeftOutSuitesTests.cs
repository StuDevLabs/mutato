namespace Engine.Tests;

/// <summary>
/// A suite discovery found that can't run is left out of a run of several, and the rest are scored (#765). Given only
/// the target, the run finds Lib.Tests, Lib.Broken.Tests (a compile error: Mapster's CS7027 suite, as far as a run can
/// tell) and Lib.NoRunner.Tests (IsTestProject, and no test runner beside it). Lib.AotTests, a console app named like a
/// suite with no test framework (Tomlyn.AotTests' shape), isn't found at all. The same broken suite named with
/// --test-project still stops the run.
///
/// Revert check: without the soft build failure the run ends at BUILD FAILED; settling the host after the join instead
/// of after each build refuses the run on Lib.NoRunner.Tests; dropping the framework check finds Lib.AotTests.
/// </summary>
[NotInParallel("fixture:LeftOutSuites")]
public class LeftOutSuitesTests
{
    private static readonly string Fx = Harness.Fixture("LeftOutSuites");
    private static readonly string Lib = Path.Combine(Fx, "Lib", "Lib.csproj");
    private static readonly string Unit = Path.Combine(Fx, "Lib.Tests", "Lib.Tests.csproj");
    private static readonly string Broken = Path.Combine(Fx, "Lib.Broken.Tests", "Lib.Broken.Tests.csproj");

    [Test]
    public async Task Found_suites_that_cannot_run_are_left_out_and_the_rest_are_scored()
    {
        Harness.CleanFixture("LeftOutSuites");
        var scratch = Harness.ScratchDir("left-out-found");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("LeftOutSuites", "--project", Lib, "--json", report, "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        await Assert.That(r.StdOut).Contains("Lib.Broken.Tests.csproj left out: its build failed — ").Because(r.Merged);
        await Assert.That(r.StdOut).Contains("CS0029").Because(r.Merged);
        await Assert.That(r.StdOut)
            .Contains("Lib.NoRunner.Tests.csproj left out: this test suite deploys no test runner mutato can bind")
            .Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("BUILD FAILED").Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("Lib.AotTests").Because(r.Merged);
        var mutants = Harness.ParseReport(report);
        await Assert.That(mutants.Count).IsGreaterThan(0).Because(r.Merged);
        await Assert.That(mutants.All(m => m.Status == "Killed")).IsTrue().Because(Harness.RenderRows(mutants));
    }

    /// <summary>A found suite whose build failed may still have written into a kept suite's output directory before it
    /// broke: with every project building into one directory, the run stops rather than score what Lib.Tests loads.
    /// Revert check: without the failed build's directory the refusal names Lib.NoRunner.Tests, or never comes.</summary>
    [Test]
    public async Task A_failed_build_into_a_kept_suites_directory_stops_the_run()
    {
        Harness.CleanFixture("LeftOutSuites");
        var scratch = Harness.ScratchDir("left-out-shared");
        var report = Path.Combine(scratch, "report.json");
        var shared = Path.Combine(scratch, "bin") + Path.DirectorySeparatorChar;

        try
        {
            var r = Harness.Mutate("LeftOutSuites", new Dictionary<string, string> { ["OutDir"] = shared },
                "--project", Lib, "--json", report, "--workers", "2");

            await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
            await Assert.That(r.ExitCode).IsEqualTo(1).Because(r.Merged);
            await Assert.That(r.Merged).Contains("Lib.Broken.Tests.csproj and Lib.Tests.csproj both build into")
                .Because(r.Merged);
            await Assert.That(File.Exists(report)).IsFalse().Because(r.Merged);
        }
        finally
        {
            Harness.CleanFixture("LeftOutSuites");
        }
    }

    [Test]
    public async Task A_named_suite_that_does_not_build_still_stops_the_run()
    {
        Harness.CleanFixture("LeftOutSuites");
        var scratch = Harness.ScratchDir("left-out-named");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("LeftOutSuites",
            "--project", Lib, "--test-project", Unit, "--test-project", Broken, "--json", report, "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(1).Because(r.Merged);
        await Assert.That(r.Merged).Contains("BUILD FAILED").Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("left out").Because(r.Merged);
        await Assert.That(File.Exists(report)).IsFalse().Because(r.Merged);
    }
}
