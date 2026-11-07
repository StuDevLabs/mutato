namespace Engine.Tests;

/// <summary>
/// The direct TUnit host is the default for a TUnit suite, so the suites it can't run faithfully
/// must fall back to MTP without the user doing anything, and the verdicts it gives must not depend
/// on what earlier runs left in the worker.
/// </summary>
public class TUnitDirectHostTests
{
    [Test, NotInParallel("fixture:TUnitHooks")]
    public async Task A_suite_with_lifecycle_hooks_falls_back_and_stays_green()
    {
        // [Before(Test)] is something the direct host doesn't run, so without the fallback the hook's
        // setup never happens.
        var r = RunAuto("TUnitHooks", "TUnitHooks/TUnitHooks.csproj", "TUnitHooks.Tests/TUnitHooks.Tests.csproj");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        await Assert.That(r.StdOut).Contains("score");
    }

    [Test, NotInParallel("fixture:TUnitPropertyInjection")]
    public async Task A_property_injection_suite_falls_back_and_stays_green()
    {
        // Newer TUnit registers [ClassDataSource<T>] properties in PropertySourceRegistry, not the
        // legacy Sources.PropertySources queue. Miss it and every test fails with an NRE.
        var r = RunAuto(
            "TUnitPropertyInjection",
            "TUnitPropertyInjection/TUnitPropertyInjection.csproj",
            "TUnitPropertyInjection.Tests/TUnitPropertyInjection.Tests.csproj");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        await Assert.That(r.StdOut).Contains("score");
    }

    /// <summary>The test here fails while an object from an earlier run is still alive, the shape of
    /// Kevlar's MetricsTests, which count live series. This host allocates too little for a GC to
    /// happen by itself. Without a collection between runs, the second pass reads as a suite that
    /// can't run twice, and every mutant after the first is falsely Killed.</summary>
    [Test, NotInParallel("fixture:TUnitDirectLeftovers")]
    public async Task Objects_left_by_an_earlier_run_do_not_decide_a_later_one()
    {
        Harness.CleanFixture("TUnitDirectLeftovers");
        var fx = Harness.Fixture("TUnitDirectLeftovers");
        var report = Path.Combine(Harness.ScratchDir("tunit-direct-leftovers"), "report.json");

        var r = Harness.Mutate("TUnitDirectLeftovers",
            "--project", Path.Combine(fx, "TUnitDirectLeftovers/TUnitDirectLeftovers.csproj"),
            "--tests-project", Path.Combine(fx, "TUnitDirectLeftovers.Tests/TUnitDirectLeftovers.Tests.csproj"),
            "--json", report,
            "--workers", "1");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("unmutated suite ran twice clean").Because(r.Merged);

        var statuses = Harness.ParseReport(report).Select(m => m.Status).ToList();
        await Assert.That(statuses.Count).IsGreaterThan(1).Because(r.Merged);
        await Assert.That(statuses).DoesNotContain("Killed").Because(r.Merged);
    }

    /// <summary>The test needs TUnit's engine, which the direct host doesn't run, so it fails there and
    /// passes on MTP: the deterministic shape of Kevlar's time-window test. Nobody asked for the direct
    /// host here, so that must not cost the user the run. Asking for it does get the failure.</summary>
    [Test, NotInParallel("fixture:TUnitDirectRedBaseline")]
    public async Task A_baseline_red_on_the_chosen_direct_host_runs_on_mtp_instead()
    {
        Harness.CleanFixture("TUnitDirectRedBaseline");
        var fx = Harness.Fixture("TUnitDirectRedBaseline");
        var report = Path.Combine(Harness.ScratchDir("tunit-direct-red-baseline"), "report.json");
        var auto = Harness.Mutate("TUnitDirectRedBaseline",
            "--project", Path.Combine(fx, "TUnitDirectRedBaseline/TUnitDirectRedBaseline.csproj"),
            "--tests-project", Path.Combine(fx, "TUnitDirectRedBaseline.Tests/TUnitDirectRedBaseline.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(auto.TimedOut).IsFalse().Because("mutato timed out:\n" + auto.Merged);
        await Assert.That(auto.StdOut).Contains("running the baseline again on MTP").Because(auto.Merged);
        await Assert.That(auto.StdOut).Contains("baseline green").Because(auto.Merged);
        await Assert.That(auto.StdOut).Contains("score");
        // Pinned nowhere, so only a test failing for another reason could kill it: the test here
        // fails on the direct host, so this holds only if the mutation workers stayed on MTP too.
        var verdicts = Harness.ParseReport(report);
        await Assert
            .That(verdicts.Single(m => m.Replacement == "x - 1").Status)
            .IsEqualTo("Survived")
            .Because(auto.Merged);

        var asked = Harness.Mutate("TUnitDirectRedBaseline",
            "--project", Path.Combine(fx, "TUnitDirectRedBaseline/TUnitDirectRedBaseline.csproj"),
            "--tests-project", Path.Combine(fx, "TUnitDirectRedBaseline.Tests/TUnitDirectRedBaseline.Tests.csproj"),
            "--host", "tunit-direct",
            "--workers", "2");

        await Assert.That(asked.Merged).Contains("baseline NOT green").Because(asked.Merged);
        await Assert.That(asked.ExitCode).IsEqualTo(1);
    }

    /// <summary>Overloads share a method name. Their ids must differ or discovery throws, and the
    /// "@" in the kill's reason shows the direct host decided it rather than a fallback.</summary>
    [Test, NotInParallel("fixture:TUnitDirectOverloads")]
    public async Task Overloaded_tests_run_on_the_direct_host()
    {
        Harness.CleanFixture("TUnitDirectOverloads");
        var fx = Harness.Fixture("TUnitDirectOverloads");
        var report = Path.Combine(Harness.ScratchDir("tunit-direct-overloads"), "report.json");
        var r = Harness.Mutate("TUnitDirectOverloads",
            "--project", Path.Combine(fx, "TUnitDirectOverloads/TUnitDirectOverloads.csproj"),
            "--tests-project", Path.Combine(fx, "TUnitDirectOverloads.Tests/TUnitDirectOverloads.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        var kill = Harness.ReportMutantNodes(report)
            .Single(m => m["replacement"]!.GetValue<string>() == "a - b");
        await Assert.That(kill["status"]!.GetValue<string>()).IsEqualTo("Killed");
        await Assert.That(kill["statusReason"]!.GetValue<string>()).Contains("Pins@");
    }

    /// <summary>TUnit doesn't run these tests, and each is the only one pinning its value. If the
    /// direct host ran them they would kill mutants no running test can see.</summary>
    [Test, NotInParallel("fixture:TUnitDirectSkips")]
    public async Task Skipped_and_explicit_tests_decide_nothing()
    {
        var statuses = await StatusesOf("TUnitDirectSkips");

        await Assert.That(statuses["a - b"]).IsEqualTo("Survived");
        await Assert.That(statuses["x - 1"]).IsEqualTo("Survived");
        await Assert.That(statuses["y - 1"]).IsEqualTo("Survived");
    }

    /// <summary>Only the engine can run a skip that decides at run time, so the suite goes to MTP.</summary>
    [Test, NotInParallel("fixture:TUnitDirectConditionalSkip")]
    public async Task A_conditional_skip_falls_back_to_mtp()
    {
        var statuses = await StatusesOf("TUnitDirectConditionalSkip");

        await Assert.That(statuses["a - b"]).IsEqualTo("Survived");
    }

    private static async Task<Dictionary<string, string>> StatusesOf(string fixture)
    {
        Harness.CleanFixture(fixture);
        var fx = Harness.Fixture(fixture);
        var report = Path.Combine(Harness.ScratchDir(fixture), "report.json");
        var r = Harness.Mutate(fixture,
            "--project", Path.Combine(fx, $"{fixture}/{fixture}.csproj"),
            "--tests-project", Path.Combine(fx, $"{fixture}.Tests/{fixture}.Tests.csproj"),
            "--json", report,
            "--workers", "2");
        await Assert.That(File.Exists(report)).IsTrue().Because("no JSON report:\n" + r.Merged);
        return Harness.ParseReport(report)
            .GroupBy(m => m.Replacement)
            .ToDictionary(g => g.Key, g => g.First().Status);
    }

    /// <summary>Kevlar's ExecutionContext.SuppressFlow tests hit code on pool threads the test's
    /// AsyncLocal doesn't reach. This host runs one test at a time, so those hits belong to the test
    /// it is running: the mutants are decided warm on it, with no cold full-suite run, and a kill is
    /// still read a second time in a fresh worker. MTP runs tests side by side and can't say which
    /// test was running, so there the same mutants still read as outside any test and go cold.</summary>
    [Test, NotInParallel("fixture:TUnitDirectSuppressedFlow")]
    public async Task A_hit_off_the_tests_flow_is_decided_warm_on_the_running_test()
    {
        Harness.CleanFixture("TUnitDirectSuppressedFlow");
        var fx = Harness.Fixture("TUnitDirectSuppressedFlow");
        var dir = Harness.ScratchDir("tunit-direct-suppressed-flow");

        (ProcResult Run, List<System.Text.Json.Nodes.JsonNode> Mutants) Mutate(string name, params string[] extra)
        {
            var report = Path.Combine(dir, name + ".json");
            string[] args =
            [
                "--project", Path.Combine(fx, "TUnitDirectSuppressedFlow/TUnitDirectSuppressedFlow.csproj"),
                "--tests-project",
                Path.Combine(fx, "TUnitDirectSuppressedFlow.Tests/TUnitDirectSuppressedFlow.Tests.csproj"),
                "--json", report,
                "--workers", "2",
                .. extra,
            ];
            var r = Harness.Mutate("TUnitDirectSuppressedFlow", args);
            return (r, File.Exists(report) ? Harness.ReportMutantNodes(report) : []);
        }

        static string Field(List<System.Text.Json.Nodes.JsonNode> ms, string replacement, string field) =>
            ms.Single(m => m["replacement"]!.GetValue<string>() == replacement)[field]!.GetValue<string>();

        var (direct, mutants) = Mutate("direct");
        await Assert.That(direct.TimedOut).IsFalse().Because("mutato timed out:\n" + direct.Merged);
        await Assert.That(mutants).IsNotEmpty().Because("no JSON report:\n" + direct.Merged);
        await Assert.That(direct.StdOut).Contains("hit off their test's async flow").Because(direct.Merged);
        await Assert.That(direct.StdOut).DoesNotContain("covered outside any test context").Because(direct.Merged);
        await Assert.That(direct.StdOut).DoesNotContain("cold full-suite run(s)").Because(direct.Merged);
        await Assert.That(Field(mutants, "x - 1", "status")).IsEqualTo("Killed").Because(direct.Merged);
        await Assert.That(Field(mutants, "x - 1", "statusReason"))
            .StartsWith("fresh worker, a kill hit off its test's flow read a second time");
        await Assert.That(Field(mutants, "x / 2", "status")).IsEqualTo("Survived").Because(direct.Merged);
        await Assert.That(Field(mutants, "x / 2", "statusReason")).StartsWith("warm lane");

        var (mtp, onMtp) = Mutate("mtp", "--host", "mtp");
        await Assert.That(mtp.TimedOut).IsFalse().Because("mutato timed out:\n" + mtp.Merged);
        await Assert.That(onMtp).IsNotEmpty().Because("no JSON report:\n" + mtp.Merged);
        await Assert.That(mtp.StdOut).DoesNotContain("hit off their test's async flow").Because(mtp.Merged);
        await Assert.That(Field(onMtp, "x - 1", "status")).IsEqualTo("Killed").Because(mtp.Merged);
        await Assert.That(Field(onMtp, "x / 2", "status")).IsEqualTo("Survived").Because(mtp.Merged);
        await Assert.That(Field(onMtp, "x / 2", "statusReason"))
            .StartsWith("cold one-shot (covered outside any test context)");
    }

    /// <summary>A suite that mostly waits gets more warm lanes than physical cores by default; one set with
    /// --workers keeps that count (LaneSizing).</summary>
    [Test, NotInParallel("fixture:TUnitDirectWaitingSuite")]
    public async Task A_suite_that_waits_may_grow_its_lanes_unless_a_count_was_set()
    {
        Harness.CleanFixture("TUnitDirectWaitingSuite");
        var fx = Harness.Fixture("TUnitDirectWaitingSuite");
        string[] args =
        [
            "--project", Path.Combine(fx, "TUnitDirectWaitingSuite/TUnitDirectWaitingSuite.csproj"),
            "--tests-project", Path.Combine(fx, "TUnitDirectWaitingSuite.Tests/TUnitDirectWaitingSuite.Tests.csproj"),
        ];

        var auto = Harness.Mutate("TUnitDirectWaitingSuite", args);
        await Assert.That(auto.TimedOut).IsFalse().Because("mutato timed out:\n" + auto.Merged);
        await Assert.That(auto.StdOut).Contains("score").Because(auto.Merged);
        // Two lanes per core can't exceed one with a single CPU, where the count has nowhere to grow. Windows
        // reads no core count yet, so it keeps its default there (CpuTopology.PhysicalCores).
        if (OperatingSystem.IsWindows())
        {
            await Assert.That(auto.StdOut).DoesNotContain("lanes     :").Because(auto.Merged);
        }
        else if (Environment.ProcessorCount >= 2)
        {
            await Assert.That(auto.StdOut).Contains("lanes     : up to").Because(auto.Merged);
        }

        var set = Harness.Mutate("TUnitDirectWaitingSuite", [.. args, "--workers", "1"]);
        await Assert.That(set.TimedOut).IsFalse().Because("mutato timed out:\n" + set.Merged);
        await Assert.That(set.StdOut).Contains("score").Because(set.Merged);
        await Assert.That(set.StdOut).DoesNotContain("lanes     :").Because(set.Merged);
    }

    private static ProcResult RunAuto(string fixture, string project, string tests)
    {
        Harness.CleanFixture(fixture);
        var fx = Harness.Fixture(fixture);
        return Harness.Mutate(fixture,
            "--project", Path.Combine(fx, project),
            "--tests-project", Path.Combine(fx, tests),
            "--workers", "2");
    }
}
