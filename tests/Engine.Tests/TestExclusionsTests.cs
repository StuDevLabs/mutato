namespace Engine.Tests;

/// <summary>
/// Tests left out one by one: <c>--exclude-test</c> by class and method, and <c>--exclude-test-category</c> by a
/// category (method's or class's, any case) or another property. Every left-out test fails, so on each host a green
/// baseline, a surviving warm mutant and a surviving cold one show that no pass ran one, and a cold kill shows that the
/// kept tests still ran.
/// </summary>
public class TestExclusionsTests
{
    [Test]
    [Arguments("Xunit", "auto", "xunit")]
    [Arguments("Xunit", "mtp", "mtp")]
    [Arguments("Xunit2", "auto", "xunit2")]
    [Arguments("Xunit2", "vstest", "vstest")]
    [Arguments("NUnit", "auto", "nunit")]
    [Arguments("NUnit", "vstest", "vstest")]
    [Arguments("MSTest", "auto", "mstest")]
    [Arguments("MSTest", "vstest", "vstest")]
    [Arguments("TUnit", "auto", "tunit")]
    [Arguments("TUnit", "mtp", "mtp")]
    public async Task A_left_out_test_runs_in_no_pass(string framework, string host, string resolved)
    {
        var root = Harness.CopyFixture("TestExclusions", $"test-exclusions-{framework}-{host}");
        var report = Path.Combine(root, "report.json");

        var r = Harness.MutateIn(root,
            "--project", Path.Combine(root, "Target", "Target.csproj"),
            "--test-project", Path.Combine(root, $"{framework}.Tests", $"{framework}.Tests.csproj"),
            "--host", host,
            "--exclude-test", "CalcTests.Left_out_by_name,DerivedTests.Left_out_where_inherited",
            "--exclude-test-category", "slow", "--exclude-test-category", "LIVE,Kind=Net",
            "--workers", "2", "--no-html", "--json", report);

        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        await Assert.That(r.StdOut).Contains($"host: {resolved}").Because(r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green (3 tests)").Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("leaves nothing out").Because(r.Merged);

        var rows = Harness.ParseReport(report);

        string StatusOf(string replacement) => rows.Single(m => m.Replacement == replacement).Status;

        await Assert.That(StatusOf("a - b")).IsEqualTo("Killed").Because(r.Merged);
        await Assert.That(StatusOf("n - n")).IsEqualTo("Survived").Because(r.Merged);
        await Assert.That(StatusOf("10 - 5")).IsEqualTo("Killed").Because(r.Merged);
        await Assert.That(StatusOf("2 - 3")).IsEqualTo("Survived").Because(r.Merged);
    }

    [Test]
    public async Task A_red_baseline_prints_the_flag_that_leaves_its_tests_out()
    {
        var root = Harness.CopyFixture("TestExclusions", "test-exclusions-red");

        var r = Harness.MutateIn(root,
            "--project", Path.Combine(root, "Target", "Target.csproj"),
            "--test-project", Path.Combine(root, "Xunit.Tests", "Xunit.Tests.csproj"),
            "--exclude-test-category", "Slow,Kind=Net,Typo",
            "--exclude-test", "Left_out_by_nmae",
            "--workers", "1", "--no-html");

        await Assert.That(r.ExitCode).IsNotEqualTo(0).Because(r.Merged);
        await Assert.That(r.Merged).Contains("--exclude-test TestExclusions.XunitSuite.").Because(r.Merged);
        foreach (var test in new[]
        {
            "CalcTests.Left_out_by_name",
            "LiveTests.Left_out_with_its_class",
            "DerivedTests.Left_out_where_inherited",
        })
        {
            await Assert.That(r.Merged).Contains($"TestExclusions.XunitSuite.{test}").Because(r.Merged);
        }
        await Assert.That(r.Merged).Contains("--exclude-test Left_out_by_nmae matches no test").Because(r.Merged);
        await Assert.That(r.Merged).Contains("--exclude-test-category Typo: nothing in").Because(r.Merged);
        await Assert.That(r.Merged).DoesNotContain("--exclude-test-category Slow: nothing").Because(r.Merged);
    }
}
