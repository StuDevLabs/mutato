namespace Engine.Tests;

/// <summary>
/// A target compiled against a newer version of a dependency than its test project deploys. The runtime refuses the
/// older copy, and under `dotnet test` VSTest's testhost then loads it from the test folder by simple name, so the
/// suite is green there. Every host that stands in for testhost must do the same, in the warm worker (baseline) and in
/// a cold one-shot (the .cctor mutant's run).
/// </summary>
[NotInParallel("fixture:OlderDependency")]
public class OlderDependencyTests
{
    [Test]
    [Arguments("xunit2", "OlderDependency.Xunit2Tests")]
    [Arguments("nunit", "OlderDependency.NUnitTests")]
    [Arguments("vstest", "OlderDependency.Xunit2Tests")]
    public async Task An_older_copy_beside_the_tests_loads_in_warm_and_cold_runs(string host, string testsProject)
    {
        Harness.CleanFixture("OlderDependency");
        var fx = Harness.Fixture("OlderDependency");
        var scratch = Harness.ScratchDir("older-dependency-" + host);
        var report = Path.Combine(scratch, "report.json");
        var traceFile = Path.Combine(scratch, "trace.jsonl");

        var r = Harness.Mutate("OlderDependency",
            new Dictionary<string, string> { ["MUTATO_TRACE"] = traceFile },
            "--project", Path.Combine(fx, "OlderDependency", "OlderDependency.csproj"),
            "--test-project", Path.Combine(fx, testsProject, testsProject + ".csproj"),
            "--host", host,
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("host: " + host).Because(r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) => rows.Single(m => m.Replacement == replacement).Status;

        await Assert.That(StatusOf("new StringSegment(text).Length - 1")).IsEqualTo("Killed");
        await Assert.That(StatusOf("2 - 3")).IsEqualTo("Survived");

        var id = Harness.ReportMutantNodes(report).Single(m => (string?)m["replacement"] == "2 - 3")["id"]!.ToString();
        await Assert.That(RunTraceTests.Trace.Read(traceFile).Spans("mutato.cold.attempt")
            .Where(a => a["id"]?.ToString() == id)).IsNotEmpty().Because(r.Merged);
    }
}
