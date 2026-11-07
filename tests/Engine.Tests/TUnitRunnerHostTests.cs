namespace Engine.Tests;

/// <summary>
/// The in-process TUnit host (--host tunit-runner) runs TUnit's own engine, so the suites the direct host
/// sends to MTP run on it without falling back, and give the verdicts TUnit's engine gives.
/// </summary>
public class TUnitRunnerHostTests
{
    [Test, NotInParallel("fixture:TUnitHooks")]
    public async Task A_suite_with_lifecycle_hooks_runs_without_falling_back()
    {
        var (r, statuses) = await Run("TUnitHooks");

        await Assert.That(r.Merged).DoesNotContain("falling back").Because(r.Merged);
        await Assert.That(statuses.Values).All().Satisfy(s => s.IsEqualTo("Killed")).Because(r.Merged);
    }

    [Test, NotInParallel("fixture:TUnitPropertyInjection")]
    public async Task A_property_injection_suite_runs_without_falling_back()
    {
        var (r, _) = await Run("TUnitPropertyInjection");

        await Assert.That(r.Merged).DoesNotContain("falling back").Because(r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
    }

    /// <summary>The test needs TUnit's engine: red on the direct host, green here, and the mutant only a
    /// failing test could kill survives.</summary>
    [Test, NotInParallel("fixture:TUnitDirectRedBaseline")]
    public async Task A_suite_that_needs_the_engine_is_green_on_it()
    {
        var (r, statuses) = await Run("TUnitDirectRedBaseline");

        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        await Assert.That(statuses["x - 1"]).IsEqualTo("Survived").Because(r.Merged);
    }

    [Test, NotInParallel("fixture:TUnitDirectLeftovers")]
    public async Task Objects_left_by_an_earlier_run_do_not_decide_a_later_one()
    {
        var (r, statuses) = await Run("TUnitDirectLeftovers", "--workers", "1");

        await Assert.That(r.StdOut).Contains("unmutated suite ran twice clean").Because(r.Merged);
        await Assert.That(statuses.Values).DoesNotContain("Killed").Because(r.Merged);
    }

    [Test, NotInParallel("fixture:TUnitDirectSkips")]
    public async Task Skipped_and_explicit_tests_decide_nothing()
    {
        var (r, statuses) = await Run("TUnitDirectSkips");

        await Assert.That(statuses["a - b"]).IsEqualTo("Survived").Because(r.Merged);
        await Assert.That(statuses["x - 1"]).IsEqualTo("Survived").Because(r.Merged);
        await Assert.That(statuses["y - 1"]).IsEqualTo("Survived").Because(r.Merged);
    }

    [Test, NotInParallel("fixture:TUnitDirectConditionalSkip")]
    public async Task A_conditional_skip_is_decided_by_the_engine()
    {
        var (r, statuses) = await Run("TUnitDirectConditionalSkip");

        await Assert.That(r.Merged).DoesNotContain("falling back").Because(r.Merged);
        await Assert.That(statuses["a - b"]).IsEqualTo("Survived").Because(r.Merged);
    }

    [Test, NotInParallel("fixture:TUnitDirectOverloads")]
    public async Task Overloaded_tests_are_told_apart()
    {
        var (r, statuses) = await Run("TUnitDirectOverloads");

        await Assert.That(statuses["a - b"]).IsEqualTo("Killed").Because(r.Merged);
    }

    /// <summary>The covering test hands its work to a pool thread under ExecutionContext.SuppressFlow, where
    /// TestContext.Current doesn't reach. The coverage pass runs one test at a time, so the hit still belongs
    /// to the test TUnit reports in progress: decided warm on it, with no cold full-suite run.</summary>
    [Test, NotInParallel("fixture:TUnitDirectSuppressedFlow")]
    public async Task A_hit_off_the_tests_flow_is_decided_warm_on_the_running_test()
    {
        Harness.CleanFixture("TUnitDirectSuppressedFlow");
        var fx = Harness.Fixture("TUnitDirectSuppressedFlow");
        var report = Path.Combine(Harness.ScratchDir("tunit-runner-suppressed-flow"), "report.json");
        var r = Harness.Mutate("TUnitDirectSuppressedFlow",
            "--project", Path.Combine(fx, "TUnitDirectSuppressedFlow/TUnitDirectSuppressedFlow.csproj"),
            "--tests-project", Path.Combine(
                fx,
                "TUnitDirectSuppressedFlow.Tests/TUnitDirectSuppressedFlow.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(File.Exists(report)).IsTrue().Because("no JSON report:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("hit off their test's async flow").Because(r.Merged);
        await Assert.That(r.StdOut).DoesNotContain("covered outside any test context").Because(r.Merged);
        await Assert.That(r.StdOut).DoesNotContain("cold full-suite run(s)").Because(r.Merged);

        var mutants = Harness.ReportMutantNodes(report);

        string Field(string replacement, string field) =>
            mutants.Single(m => m["replacement"]!.GetValue<string>() == replacement)[field]!.GetValue<string>();

        await Assert.That(Field("x - 1", "status")).IsEqualTo("Killed").Because(r.Merged);
        await Assert.That(Field("x - 1", "statusReason"))
            .StartsWith("fresh worker, a kill hit off its test's flow read a second time");
        await Assert.That(Field("x / 2", "status")).IsEqualTo("Survived").Because(r.Merged);
        await Assert.That(Field("x / 2", "statusReason")).StartsWith("warm lane");
    }

    private static async Task<(ProcResult Result, Dictionary<string, string> Statuses)> Run(
        string fixture,
        params string[] extra)
    {
        Harness.CleanFixture(fixture);
        var fx = Harness.Fixture(fixture);
        var report = Path.Combine(Harness.ScratchDir(fixture + "-runner"), "report.json");
        var r = Harness.Mutate(fixture,
            [
                "--project", Path.Combine(fx, $"{fixture}/{fixture}.csproj"),
                "--tests-project", Path.Combine(fx, $"{fixture}.Tests/{fixture}.Tests.csproj"),
                "--json", report,
                "--host", "tunit-runner",
                .. extra.Length > 0 ? extra : ["--workers", "2"],
            ]);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(File.Exists(report)).IsTrue().Because("no JSON report:\n" + r.Merged);
        var statuses = Harness.ParseReport(report)
            .GroupBy(m => m.Replacement)
            .ToDictionary(g => g.Key, g => g.First().Status);
        return (r, statuses);
    }
}
