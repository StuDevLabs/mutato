namespace Engine.Tests;

/// <summary>
/// The in-process xUnit v2 host: drives the suite's own <c>xunit.execution.dotnet.dll</c> directly without the
/// VSTest adapter, for coverage, priority-staged warm reruns, and cold one-shots. Pins auto-selection on standard
/// and adapterless xUnit v2 suites, exact warm and cold verdicts, test-class selection, and cold first-failure bail.
/// </summary>
public class Xunit2HostTests
{
    [Test, NotInParallel("fixture:VsTestOnly")]
    [Arguments("--test-class", "VsTestOnly.Tests.CalcTests")]
    [Arguments("--exclude-test-class", "VsTestOnly.Tests.OtherTests")]
    public async Task Xunit_v2_suite_defaults_to_the_native_host_with_exact_verdicts(string flag, string value)
    {
        Harness.CleanFixture("VsTestOnly");
        var fx = Harness.Fixture("VsTestOnly");
        var scratch = Harness.ScratchDir("xunit2-host");
        var report = Path.Combine(scratch, "report.json");
        var traceFile = Path.Combine(scratch, "trace.jsonl");

        var r = Harness.Mutate("VsTestOnly",
            new Dictionary<string, string> { ["MUTATO_TRACE"] = traceFile, ["MUTATO_COLD_PROBE"] = "0" },
            "--project", Path.Combine(fx, "VsTestOnly", "VsTestOnly.csproj"),
            "--test-project", Path.Combine(fx, "VsTestOnly.Tests", "VsTestOnly.Tests.csproj"),
            flag, value,
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        await Assert.That(r.StdOut).Contains("host: xunit2");
        await Assert.That(r.StdOut).Contains("baseline green");

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) =>
            rows.Single(m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed");
        await Assert.That(StatusOf("n - n")).IsEqualTo("Survived");
        await Assert.That(StatusOf("10 - 5")).IsEqualTo("Killed");
        await Assert.That(StatusOf("2 - 3")).IsEqualTo("Survived");

        var id = Harness.ReportMutantNodes(report).Single(m => (string?)m["replacement"] == "10 - 5")["id"]!.ToString();
        var attempts = RunTraceTests.Trace.Read(traceFile)
            .Spans("mutato.cold.attempt")
            .Where(a => a["id"]?.ToString() == id)
            .ToList();
        await Assert.That(attempts).IsNotEmpty().Because(r.Merged);
        foreach (var attempt in attempts)
        {
            await Assert.That((string?)attempt["exit_reason"]).IsEqualTo("test-failed").Because(attempt.ToJsonString());
            await Assert.That((int?)attempt["tests_failed"]).IsEqualTo(1).Because(attempt.ToJsonString());
        }
    }

    [Test, NotInParallel("fixture:VsTestOnly")]
    public async Task Adapterless_xunit_v2_suite_runs_natively_without_vstest_adapter()
    {
        Harness.CleanFixture("VsTestOnly");
        var fx = Harness.Fixture("VsTestOnly");
        var report = Path.Combine(Harness.ScratchDir("xunit2-adapterless"), "report.json");

        var r = Harness.Mutate("VsTestOnly",
            "--project", Path.Combine(fx, "VsTestOnly", "VsTestOnly.csproj"),
            "--test-project", Path.Combine(fx, "VsTestOnly.NoRunner.Tests", "VsTestOnly.NoRunner.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        await Assert.That(r.StdOut).Contains("host: xunit2");
        await Assert.That(r.StdOut).Contains("baseline green");
    }
}
