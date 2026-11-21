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
            "--tests-project", Path.Combine(fx, "TUnitOlderLostFailure.Tests/TUnitOlderLostFailure.Tests.csproj"),
            "--host", "tunit-runner",
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.Merged).Contains("baseline NOT green: 1 passed, 1 failed").Because(r.Merged);
        await Assert.That(r.Merged).Contains("TimeoutException: Permit 1 stalled.").Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(1);
        var t = RunTraceTests.Trace.Read(traceFile);
        await Assert.That(t.Points("host.fallback")).IsEmpty();
        await Assert.That(t.Points("baseline.failure").Select(p => ((string?)p["host"])!))
            .All().Satisfy(h => h.IsEqualTo("tunit-runner"));
    }

    /// <summary>
    /// A test stuck asleep past its cooperative kill (a task the mutant never completes) is abandoned
    /// rather than killed with its worker (#534): the mutant is scored the same, and the worker serves the
    /// next mutant, whose session runs the same [NotInParallel] class beside the stuck one. A test that
    /// spins in test code still ends its worker. A stuck delay that wakes later is reported by the run it
    /// woke in, and its worker replaced. Against a run with abandoning off, no verdict moves.
    /// </summary>
    [Test, NotInParallel("fixture:TUnitAbandon")]
    public async Task A_hang_asleep_is_abandoned_and_the_worker_serves_the_next_mutant()
    {
        var on = RunAbandon("on", []);
        var off = RunAbandon("off", new() { ["MUTATO_ABANDON_MAX"] = "0" });

        foreach (var r in new[] { on, off })
        {
            await Assert.That(r.Result.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Result.Merged);
            await Assert.That(r.Statuses.Count).IsEqualTo(13).Because(r.Result.Merged);
        }

        await Assert.That(on.Statuses).IsEquivalentTo(off.Statuses).Because(on.Result.Merged + off.Result.Merged);

        // The pause's long delay, the dropped SetResult and the false condition sleep; Ready's false spins.
        string[] asleep = ["11 true", "16 x <= 0", "18 /* removed */"];
        foreach (var m in asleep)
        {
            await Assert.That(on.Decisions[m]).IsEqualTo("abandon").Because(on.Result.Merged);
            await Assert.That(off.Decisions[m]).IsEqualTo("hard-kill").Because(off.Result.Merged);
        }

        await Assert.That(on.Decisions["28 x <= 0"]).IsEqualTo("hard-kill").Because(on.Result.Merged);
        await Assert.That(on.Statuses["28 x <= 0"]).IsEqualTo("Killed");
        // Decided by their own tests, in a worker that had abandoned a run of the same class.
        foreach (var m in new[] { "11 false", "11 0", "16 x >= 0", "24 a - b", "24 0" })
        {
            await Assert.That(on.Decisions[m]).IsEqualTo("res").Because(on.Result.Merged);
        }

        await Assert.That(on.Result.StdOut).Contains("3 hang(s) were asleep past their cooperative kill and abandoned")
            .Because(on.Result.Merged);
        await Assert.That(off.Result.StdOut).DoesNotContain("abandoned in place").Because(off.Result.Merged);

        // The pause wakes 2 s into its run, half a second after it was abandoned: in the next hang's run.
        var pause = on.Ids["11 true"];
        await Assert.That(on.Trace.Spans("mutato.warm.run").Any(r => (int?)r["woke_from"] == pause))
            .IsTrue().Because(on.Result.Merged);
        await Assert.That(on.Trace.Spans("mutato.worker").Count(w => (string?)w["reason"] == "recycle-abandon"))
            .IsGreaterThanOrEqualTo(1);
    }

    private sealed record AbandonRun(
        ProcResult Result,
        Dictionary<string, string> Statuses,
        Dictionary<string, string?> Decisions,
        Dictionary<string, int> Ids,
        RunTraceTests.Trace Trace);

    // Mutants keyed "<line> <replacement>": two methods here share replacements.
    private static AbandonRun RunAbandon(string name, Dictionary<string, string> env)
    {
        const string fixture = "TUnitAbandon";
        Harness.CleanFixture(fixture);
        var fx = Harness.Fixture(fixture);
        var scratch = Harness.ScratchDir(fixture + "-" + name);
        var report = Path.Combine(scratch, "report.json");
        var traceFile = Path.Combine(scratch, "trace.jsonl");
        env["MUTATO_TRACE"] = traceFile;
        var r = Harness.Mutate(fixture, env,
            "--project", Path.Combine(fx, $"{fixture}/{fixture}.csproj"),
            "--tests-project", Path.Combine(fx, $"{fixture}.Tests/{fixture}.Tests.csproj"),
            "--json", report,
            "--host", "tunit-runner",
            "--workers", "1");
        if (!File.Exists(report))
        {
            return new AbandonRun(r, [], [], [], new RunTraceTests.Trace([]));
        }

        var mutants = Harness.ReportMutantNodes(report).ToDictionary(
            m => $"{(int)m["location"]!["start"]!["line"]!} {(string)m["replacement"]!}",
            m => m);
        var trace = RunTraceTests.Trace.Read(traceFile);
        var decisions = trace.Spans("mutato.warm.mutant")
            .Where(m => m["decision"] is not null)
            .GroupBy(m => (int)m["id"]!)
            .ToDictionary(g => g.Key, g => (string?)g.Last()["decision"]);
        return new AbandonRun(
            r,
            mutants.ToDictionary(kv => kv.Key, kv => (string)kv.Value["status"]!),
            mutants.ToDictionary(kv => kv.Key, kv => decisions.GetValueOrDefault(int.Parse((string)kv.Value["id"]!))),
            mutants.ToDictionary(kv => kv.Key, kv => int.Parse((string)kv.Value["id"]!)),
            trace);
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
                "--tests-project", Path.Combine(fx, $"{fixture}.Tests/{fixture}.Tests.csproj"),
                "--json", report,
                "--host", "tunit-runner",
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
