namespace Engine.Tests;

/// <summary>
/// A suite discovery found that can't run is left out of a run of several, and the rest are scored. Given only
/// the target, the run finds Lib.Tests, Lib.Broken.Tests (a compile error) and Lib.NoRunner.Tests (IsTestProject, and
/// no test runner beside it). Lib.AotTests, a console app named like a suite with no test framework, isn't found at
/// all. The same broken suite named with --test-project still stops the run. Lib.Red.Tests builds and binds, and one of its tests fails: a red baseline is
/// never left out for the user, found or named, and stops the run naming the user's choices; the found run here
/// takes one of them, --exclude-test-class.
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
    private static readonly string Red = Path.Combine(Fx, "Lib.Red.Tests", "Lib.Red.Tests.csproj");

    [Test]
    public async Task Found_suites_that_cannot_run_are_left_out_and_the_rest_are_scored()
    {
        Harness.CleanFixture("LeftOutSuites");
        var scratch = Harness.ScratchDir("left-out-found");
        var report = Path.Combine(scratch, "report.json");

        // The user's explicit choice for the red suite: its failing class left out.
        var r = Harness.Mutate("LeftOutSuites", "--project", Lib, "--exclude-test-class", "Lib.Red.Tests.RedTests",
            "--json", report, "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        await Assert.That(r.StdOut).Contains("Lib.Broken.Tests.csproj left out: its build failed — ").Because(r.Merged);
        await Assert.That(r.StdOut).Contains("CS0029").Because(r.Merged);
        await Assert.That(r.StdOut)
            .Contains("Lib.NoRunner.Tests.csproj left out: this test suite deploys no test runner mutato can bind")
            .Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("BUILD FAILED").Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("Lib.AotTests").Because(r.Merged);
        await Assert.That(r.StdOut).Contains("Lib.Red.Tests skipped").Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("baseline NOT green").Because(r.Merged);
        var mutants = Harness.ParseReport(report);
        await Assert.That(mutants.Count).IsGreaterThan(0).Because(r.Merged);
        await Assert.That(mutants.All(m => m.Status == "Killed")).IsTrue().Because(Harness.RenderRows(mutants));
    }

    [Test]
    public async Task A_found_suite_whose_baseline_is_red_stops_the_run_and_names_the_choices()
    {
        Harness.CleanFixture("LeftOutSuites");
        var scratch = Harness.ScratchDir("left-out-found-red");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("LeftOutSuites", "--project", Lib, "--json", report, "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(1).Because(r.Merged);
        await Assert.That(r.Merged).Contains("baseline NOT green in Lib.Red.Tests").Because(r.Merged);
        await Assert.That(r.Merged).Contains("failing in Lib.Red.Tests: RedTests.Always_fails").Because(r.Merged);
        await Assert.That(r.Merged).Contains("  - leave them out: --exclude-test-class Lib.Red.Tests.RedTests")
            .Because(r.Merged);
        await Assert.That(r.Merged).Contains("  - leave Lib.Red.Tests out: name the suites to run with --test-project")
            .Because(r.Merged);
        // Wherever crossgen2 can be had, the suite's packages ran as precompiled code, which can fail a test the JIT's
        // code passes.
        if (!r.Merged.Contains("precompile: off", StringComparison.Ordinal))
        {
            await Assert.That(r.Merged).Contains("ran as ReadyToRun code").Because(r.Merged);
            await Assert.That(r.Merged).Contains("  - run without precompiled code: --no-precompile").Because(r.Merged);
        }
        await Assert.That(File.Exists(report)).IsFalse().Because(r.Merged);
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

    [Test]
    public async Task A_named_suite_whose_baseline_is_red_still_stops_the_run()
    {
        Harness.CleanFixture("LeftOutSuites");
        var scratch = Harness.ScratchDir("left-out-named-red");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("LeftOutSuites",
            "--project", Lib, "--test-project", Unit, "--test-project", Red, "--json", report, "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(1).Because(r.Merged);
        await Assert.That(r.Merged).Contains("baseline NOT green in Lib.Red.Tests").Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("left out").Because(r.Merged);
        await Assert.That(File.Exists(report)).IsFalse().Because(r.Merged);
    }
}
