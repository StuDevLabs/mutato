namespace Engine.Tests;

/// <summary>
/// The in-process TUnit host (--host tunit) runs TUnit's own engine, so the suites the direct host
/// sends to MTP run on it without falling back, and give the verdicts TUnit's engine gives.
/// </summary>
public class TUnitRunnerHostTests
{
    [Test, NotInParallel("fixture:TUnitHooks")]
    public async Task A_suite_with_lifecycle_hooks_runs_without_falling_back()
    {
        var (r, statuses, _) = await Run("TUnitHooks");

        await Assert.That(r.Merged).DoesNotContain("falling back").Because(r.Merged);
        await Assert.That(statuses.Values).All().Satisfy(s => s.IsEqualTo("Killed")).Because(r.Merged);
    }

    [Test, NotInParallel("fixture:TUnitPropertyInjection")]
    public async Task A_property_injection_suite_runs_without_falling_back()
    {
        var (r, _, _) = await Run("TUnitPropertyInjection");

        await Assert.That(r.Merged).DoesNotContain("falling back").Because(r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
    }

    /// <summary>The test needs TUnit's engine: red on the direct host, green here, and the mutant only a
    /// failing test could kill survives.</summary>
    [Test, NotInParallel("fixture:TUnitDirectRedBaseline")]
    public async Task A_suite_that_needs_the_engine_is_green_on_it()
    {
        var (r, statuses, _) = await Run("TUnitDirectRedBaseline");

        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        await Assert.That(statuses["x - 1"]).IsEqualTo("Survived").Because(r.Merged);
    }

    [Test, NotInParallel("fixture:TUnitDirectLeftovers")]
    public async Task Objects_left_by_an_earlier_run_do_not_decide_a_later_one()
    {
        var (r, statuses, _) = await Run("TUnitDirectLeftovers", "--workers", "1");

        await Assert.That(r.StdOut).Contains("unmutated suite ran twice clean").Because(r.Merged);
        await Assert.That(statuses.Values).DoesNotContain("Killed").Because(r.Merged);
    }

    [Test, NotInParallel("fixture:TUnitDirectSkips")]
    public async Task Skipped_and_explicit_tests_decide_nothing()
    {
        var (r, statuses, _) = await Run("TUnitDirectSkips");

        await Assert.That(statuses["a - b"]).IsEqualTo("Survived").Because(r.Merged);
        await Assert.That(statuses["x - 1"]).IsEqualTo("Survived").Because(r.Merged);
        await Assert.That(statuses["y - 1"]).IsEqualTo("Survived").Because(r.Merged);
    }

    [Test, NotInParallel("fixture:TUnitDirectConditionalSkip")]
    public async Task A_conditional_skip_is_decided_by_the_engine()
    {
        var (r, statuses, _) = await Run("TUnitDirectConditionalSkip");

        await Assert.That(r.Merged).DoesNotContain("falling back").Because(r.Merged);
        await Assert.That(statuses["a - b"]).IsEqualTo("Survived").Because(r.Merged);
    }

    [Test, NotInParallel("fixture:TUnitDirectOverloads")]
    public async Task Overloaded_tests_are_told_apart()
    {
        var (r, statuses, _) = await Run("TUnitDirectOverloads");

        await Assert.That(statuses["a - b"]).IsEqualTo("Killed").Because(r.Merged);
    }

    /// <summary>The suite turns on TUnit's adaptive parallelism from a hook with a maximum of 8, and its tests
    /// fail on this host if another test is in flight. Unpinned, TUnit raised the limit within seconds and the
    /// baseline went red.</summary>
    [Test, NotInParallel("fixture:TUnitAdaptiveLimit")]
    public async Task Adaptive_parallelism_set_by_the_suite_keeps_one_test_at_a_time()
    {
        var (r, statuses, _) = await Run("TUnitAdaptiveLimit");

        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        await Assert.That(statuses["a - b"]).IsEqualTo("Killed").Because(r.Merged);
    }

    /// <summary>Under the mutant the test's data source throws, so TUnit can't build the test, and a run
    /// filtered to its uid drops it without a result. The runner counts the missing result as a failure, as a
    /// whole-suite run reports it, so the mutant is killed.</summary>
    [Test, NotInParallel("fixture:TUnitRunnerUnbuildable")]
    public async Task A_test_its_mutant_stops_from_being_built_is_killed()
    {
        var (r, statuses, reasons) = await Run("TUnitRunnerUnbuildable");

        await Assert.That(statuses["1 - 1"]).IsEqualTo("Killed").Because(r.Merged);
        await Assert.That(reasons["1 - 1"]).Contains("Divisor_is_positive(5) — the test produced no result")
            .Because(r.Merged);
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
            "--test-project", Path.Combine(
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
            .StartsWith("fresh worker, a kill hit off its test's flow");
        // Off the flow of one test, but killed by one that calls it on its own.
        await Assert.That(Field("x + 7", "status")).IsEqualTo("Killed").Because(r.Merged);
        await Assert.That(Field("x + 7", "statusReason")).StartsWith("warm lane");
        await Assert.That(Field("x / 2", "status")).IsEqualTo("Survived").Because(r.Merged);
        await Assert.That(Field("x / 2", "statusReason")).StartsWith("warm lane");
    }

    /// <summary>TUnit 1.66 reads the client info unguarded when it reports a failure, so a host without one
    /// lost every failure, and a red baseline read green. The failure arrives with its own message, on this
    /// host: a fallback to MTP would report it too and hide the loss.</summary>
    [Test, NotInParallel("fixture:TUnitOlderLostFailure")]
    public async Task A_failure_on_an_older_TUnit_reaches_the_baseline()
    {
        Harness.CleanFixture("TUnitOlderLostFailure");
        var traceFile = Path.Combine(Harness.ScratchDir("tunit-runner-older-lost-failure"), "trace.jsonl");
        var fx = Harness.Fixture("TUnitOlderLostFailure");
        var r = Harness.Mutate("TUnitOlderLostFailure",
            new Dictionary<string, string> { ["MUTATO_TRACE"] = traceFile },
            "--project", Path.Combine(fx, "TUnitOlderLostFailure/TUnitOlderLostFailure.csproj"),
            "--test-project", Path.Combine(fx, "TUnitOlderLostFailure.Tests/TUnitOlderLostFailure.Tests.csproj"),
            "--host", "tunit",
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.Merged).Contains("baseline NOT green: 1 passed, 1 failed").Because(r.Merged);
        await Assert.That(r.Merged).Contains("TimeoutException: Permit 1 stalled.").Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(1);
        var t = RunTraceTests.Trace.Read(traceFile);
        await Assert.That(t.Points("host.fallback")).IsEmpty();
        await Assert.That(t.Points("baseline.failure").Select(p => ((string?)p["host"])!))
            .All().Satisfy(h => h.IsEqualTo("tunit"));
    }

    /// <summary>A string argument holding a lone surrogate puts one in its test's display name, which no UTF-8 can
    /// carry: written with the default UTF-8, the coverage pass's names throw and the worker dies before any mutant is
    /// scored. The name reaches the report with the surrogate spelled as its escape.</summary>
    [Test, NotInParallel("fixture:TUnitLoneSurrogate")]
    public async Task A_lone_surrogate_in_a_test_argument_is_scored_like_any_other_argument()
    {
        Harness.CleanFixture("TUnitLoneSurrogate");
        var fx = Harness.Fixture("TUnitLoneSurrogate");
        var report = Path.Combine(Harness.ScratchDir("tunit-runner-lone-surrogate"), "report.json");
        var r = Harness.Mutate("TUnitLoneSurrogate",
            "--project", Path.Combine(fx, "TUnitLoneSurrogate/TUnitLoneSurrogate.csproj"),
            "--test-project", Path.Combine(fx, "TUnitLoneSurrogate.Tests/TUnitLoneSurrogate.Tests.csproj"),
            "--json", report,
            "--host", "tunit",
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        await Assert.That(Harness.ParseReport(report).Select(m => m.Status)).Contains("Killed").Because(r.Merged);
        // In the JSON, the escape's own backslash is escaped again.
        var json = await File.ReadAllTextAsync(report);
        await Assert.That(json).Contains("""Length_counts_chars(\\uD800)""").Because(json);
    }

    private static async Task<(ProcResult Result, Dictionary<string, string> Statuses, Dictionary<string, string?> Reasons)> Run(
        string fixture,
        params string[] extra)
    {
        Harness.CleanFixture(fixture);
        var fx = Harness.Fixture(fixture);
        var scratch = Harness.ScratchDir(fixture + "-runner");
        var report = Path.Combine(scratch, "report.json");
        var traceFile = Path.Combine(scratch, "trace.jsonl");
        var r = Harness.Mutate(fixture,
            new Dictionary<string, string> { ["MUTATO_TRACE"] = traceFile },
            [
                "--project", Path.Combine(fx, $"{fixture}/{fixture}.csproj"),
                "--test-project", Path.Combine(fx, $"{fixture}.Tests/{fixture}.Tests.csproj"),
                "--json", report,
                "--host", "tunit",
                .. extra.Length > 0 ? extra : ["--workers", "2"],
            ]);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(File.Exists(report)).IsTrue().Because("no JSON report:\n" + r.Merged);
        // A worker that can't bind the driver falls back to MTP and says so only on its own stderr, which
        // the run doesn't show: the trace is where a fallback is seen.
        await Assert.That(RunTraceTests.Trace.Read(traceFile).Points("host.fallback")).IsEmpty().Because(r.Merged);
        var statuses = Harness.ParseReport(report)
            .GroupBy(m => m.Replacement)
            .ToDictionary(g => g.Key, g => g.First().Status);
        var reasons = Harness.ReportMutantNodes(report)
            .GroupBy(m => m["replacement"]!.GetValue<string>())
            .ToDictionary(g => g.Key, g => (string?)g.First()["statusReason"]);
        return (r, statuses, reasons);
    }
}
