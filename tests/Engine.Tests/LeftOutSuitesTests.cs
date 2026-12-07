namespace Engine.Tests;

/// <summary>
/// A suite discovery found that can't run is left out of a run of several, and the rest are scored (#765). Given only
/// the target, the run finds Lib.Tests, Lib.Broken.Tests (a compile error: Mapster's CS7027 suite, as far as a run can
/// tell) and Lib.NoRunner.Tests (IsTestProject, and no test runner beside it). Lib.AotTests, a console app named like a
/// suite with no test framework (Tomlyn.AotTests' shape), isn't found at all. The same broken suite named with
/// --test-project still stops the run. Lib.Red.Tests builds and binds, and one of its tests fails: found, it is left out
/// once its coverage pass is red and the run goes on (#856); named, it stops the run.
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
        // #856: its baseline red, the found suite is said and passed by, and the summary's line for it says so.
        await Assert.That(r.StdOut).Contains(
                "! Lib.Red.Tests left out: its baseline is red, 1 failing test (RedTests.Always_fails); ")
            .Because(r.Merged);
        await Assert.That(r.StdOut).Contains(
                "--exclude-test-class Lib.Red.Tests.RedTests keeps the suite in the run if it has other tests")
            .Because(r.Merged);
        // Its coverage pass ran, and its time is said with it (and counted in the coverage phase).
        await Assert.That(System.Text.RegularExpressions.Regex.IsMatch(r.StdOut,
                @"Lib\.Red\.Tests +left out: its baseline is red, 1 failing test · \d+\.\ds"))
            .IsTrue().Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("baseline NOT green in").Because(r.Merged);
        var mutants = Harness.ParseReport(report);
        await Assert.That(mutants.Count).IsGreaterThan(0).Because(r.Merged);
        await Assert.That(mutants.All(m => m.Status == "Killed")).IsTrue().Because(Harness.RenderRows(mutants));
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
