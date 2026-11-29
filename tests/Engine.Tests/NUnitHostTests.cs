namespace Engine.Tests;

/// <summary>
/// The in-process NUnit host (#663): NUnit 3.14 and later run through the suite's own framework
/// (<c>FrameworkController</c>), not the VSTest adapter, for the coverage pass, every warm rerun and the cold
/// one-shot. Pins: auto-selection on the adapter fixtures (whose <c>--host vstest</c> runs stay in
/// VsTestHostTests) with the same forced verdicts, and on an adapterless NUnit 5 suite: the first-failure bail,
/// explicit tests left out, <c>[Random]</c> rows and repeated names matched across workers, a test selection, and
/// a cold kill that names its test.
/// </summary>
public class NUnitHostTests
{
    [Test, NotInParallel("fixture:NUnitVsTest")]
    public async Task NUnit_4_suite_defaults_to_the_native_host_with_exact_verdicts() =>
        await VsTestHostTests.NUnitSuiteRunsWithExactVerdicts("NUnitVsTest", host: null);

    [Test, NotInParallel("fixture:NUnit3VsTest")]
    public async Task NUnit_3_14_the_floor_runs_on_the_native_host_with_exact_verdicts() =>
        await VsTestHostTests.NUnitSuiteRunsWithExactVerdicts("NUnit3VsTest", host: null);

    [Test, NotInParallel("fixture:NUnitNative")]
    [Arguments(new string[0], 33)]
    [Arguments(new[] { "--exclude-test-class", "NUnitNative.Tests.TailTests" }, 3)]
    public async Task Adapterless_NUnit_5_suite_runs_natively_and_bails_at_the_first_failure(string[] selection,
        int addCoverage)
    {
        Harness.CleanFixture("NUnitNative");
        var fx = Harness.Fixture("NUnitNative");
        var scratch = Harness.ScratchDir("nunit-native-" + addCoverage);
        var report = Path.Combine(scratch, "report.json");
        var traceFile = Path.Combine(scratch, "trace.jsonl");

        string[] args = [
            "--project", Path.Combine(fx, "NUnitNative", "NUnitNative.csproj"),
            "--tests-project", Path.Combine(fx, "NUnitNative.Tests", "NUnitNative.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            .. selection];
        var r = Harness.Mutate("NUnitNative", new Dictionary<string, string> { ["MUTATO_TRACE"] = traceFile }, args);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode == 0).IsTrue().Because($"expected exit 0, got {r.ExitCode}:\n" + r.Merged);
        // No adapter beside the tests: only the native host can run them at all.
        await Assert.That(r.StdOut).Contains("host: nunit — in-process NUnit 5.");
        // Two explicit tests fail whenever they run: a green baseline means neither did.
        await Assert.That(r.StdOut).Contains("baseline green");

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) =>
            rows.Single(m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed");
        await Assert.That(StatusOf("n - n")).IsEqualTo("Survived"); // two Twice_zero rows, one full name
        await Assert.That(StatusOf("10 - 5")).IsEqualTo("Killed"); // cold .cctor kill — the native one-shot
        // Triple is reached only by the [Random] rows, whose names carry the drawn values. The coverage worker and
        // the warm worker draw the same ones, or the rerun finds none of its covering tests.
        await Assert.That(StatusOf("n / 3")).IsEqualTo("Killed");

        var nodes = Harness.ReportMutantNodes(report);
        var add = nodes.Single(m => (string?)m["replacement"] == "a - b");
        // The selection reached the full pass: the tail's 30 rows cover Add only when they are in it.
        await Assert.That(add["coveredBy"]!.AsArray().Count).IsEqualTo(addCoverage);
        // The cold kill names its test: the bail's diagnostics go to the real stderr, not NUnit's output capture.
        var cctor = nodes.Single(m => (string?)m["replacement"] == "10 - 5");
        await Assert.That(cctor["killedBy"]?.AsArray().Count ?? 0).IsEqualTo(1).Because(cctor.ToJsonString());

        // The bail: with the tail in, 33 tests cover Add and every one fails under "a - b". A run that stops at
        // the first failure fails one, or a few if the stop lands late.
        var addId = (string)add["id"]!;
        var killRuns = RunTraceTests.Trace.Read(traceFile)
            .Spans("mutato.warm.run")
            .Where(s => s["id"]?.ToString() == addId && (int?)s["failed"] > 0)
            .ToList();
        await Assert.That(killRuns).IsNotEmpty().Because(r.Merged);
        await Assert.That(killRuns.Max(s => (int)s["failed"]!)).IsLessThanOrEqualTo(2);
    }
}
