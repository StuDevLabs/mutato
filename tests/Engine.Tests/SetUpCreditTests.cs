using System.Text.Json.Nodes;

namespace Engine.Tests;

/// <summary>
/// MSTest and TUnit run class and assembly set-up inside the first test that needs it, after that test is reported
/// started, so the coverage pass sees the set-up's code in that test alone. What the first test of a class with set-up
/// reached belongs to every test of the class, and what the run's first test reached, when the suite has assembly
/// set-up, to the whole suite: a mutant only set-up runs is killed by a later test that checks what the set-up built.
/// </summary>
[NotInParallel("fixture:SetUpCredit")]
public class SetUpCreditTests
{
    [Test]
    [Arguments("SetUpCredit.MSTest", "mstest")]
    [Arguments("SetUpCredit.MSTest", "vstest")]
    [Arguments("SetUpCredit.TUnit", "tunit")]
    public async Task Code_only_set_up_runs_is_checked_by_the_tests_after_the_first(string testProject, string host)
    {
        Harness.CleanFixture("SetUpCredit");
        var fx = Harness.Fixture("SetUpCredit");
        var report = Path.Combine(Harness.ScratchDir("set-up-credit-" + host), "report.json");

        var r = Harness.Mutate("SetUpCredit",
            "--project", Path.Combine(fx, "SetUpCredit", "SetUpCredit.csproj"),
            "--test-project", Path.Combine(fx, testProject, testProject + ".csproj"),
            "--host", host,
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(File.Exists(report))
            .IsTrue()
            .Because("no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);

        var mutants = Harness.ReportMutantNodes(report);
        var all = string.Join("\n", mutants.Select(m => m.ToJsonString()));
        var testNames = JsonNode.Parse(File.ReadAllText(report))!["testFiles"]!.AsObject()
            .SelectMany(file => file.Value!["tests"]!.AsArray())
            .ToDictionary(test => (string)test!["id"]!, test => (string)test!["name"]!);

        JsonNode Of(string description) => mutants.Single(m => (string?)m["description"] == description);

        string Status(JsonNode mutant) => (string)mutant["status"]!;

        // Class set-up: credited to every test of the class, so the test that checks it covers it.
        var classLevel = Of("\"class_ref\" -> \"\"");
        await Assert.That(Status(classLevel)).IsEqualTo("Killed").Because(all);
        await Assert
            .That(classLevel["coveredBy"]!.AsArray().Select(id => testNames[(string)id!]))
            .Contains(name => name.Contains("B_checks_class", StringComparison.Ordinal))
            .Because(all);

        // Assembly set-up: no tests short of the whole suite share it.
        await Assert.That(Status(Of("\"asm_ref\" -> \"\""))).IsEqualTo("Killed").Because(all);

        // Set-up runs it and no test reads it.
        await Assert.That(Status(Of("true -> false"))).IsEqualTo("Survived")
            .Because(all);
    }

    /// <summary>A slow class set-up runs inside whichever test of its class runs first, on that test's clock: the
    /// coverage pass's time for the set-up goes on the budget of every test that may carry it, so a mutant only a
    /// later test covers isn't ended as that test overstaying, and what it can't kill reads Survived.</summary>
    [Test]
    [Arguments("SetUpCredit.MSTest", "mstest")]
    [Arguments("SetUpCredit.MSTest", "vstest")]
    [Arguments("SetUpCredit.TUnit", "tunit")]
    public async Task A_slow_class_set_up_is_not_read_as_a_test_overstaying(string testProject, string host)
    {
        Harness.CleanFixture("SetUpCredit");
        var fx = Harness.Fixture("SetUpCredit");
        var report = Path.Combine(Harness.ScratchDir("set-up-credit-slow-" + host), "report.json");

        var r = Harness.Mutate("SetUpCredit",
            new Dictionary<string, string> { ["SETUP_CREDIT_SLOW"] = "1" },
            "--project", Path.Combine(fx, "SetUpCredit", "SetUpCredit.csproj"),
            "--test-project", Path.Combine(fx, testProject, testProject + ".csproj"),
            "--test-class", "*SlowSetUpTests",
            "--host", host,
            "--json", report,
            "--workers", "1");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(File.Exists(report))
            .IsTrue()
            .Because("no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);

        var twice = Harness.ParseReport(report).Where(m => m.File == "Calc.cs").ToList();
        var all = string.Join("\n", twice);
        await Assert.That(twice).IsNotEmpty().Because(r.Merged);
        await Assert.That(twice.All(m => m.Status == "Survived")).IsTrue().Because(all + "\n" + r.Merged);
    }
}
