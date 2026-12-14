namespace Engine.Tests;

public class MSTestMtpSettingsTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Native_MSTest_settings_apply_in_baseline_warm_and_cold_runs(bool runsettings)
    {
        var root = Harness.CopyFixture("MSTestSettings", $"mstest-settings-{runsettings}");
        var testDir = Path.Combine(root, "Tests");
        var settings = Path.Combine(testDir, "suite settings.runsettings");
        if (runsettings)
        {
            File.Delete(Path.Combine(testDir, "testconfig.json"));
        }

        var tests = Path.Combine(testDir, "Tests.csproj");
        var build = Harness.DotNet(root, "build", tests);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Merged);
        var output = Path.Combine(testDir, "bin", "Debug", "net10.0");
        const string classFilter = "ClassName=MSTestSettings.SettingsTests";
        var native = Harness.Run("dotnet",
            ["exec", Path.Combine(output, "Tests.dll"), "--filter",
                runsettings ? classFilter : $"(TestCategory!=Noise)&({classFilter})",
                .. runsettings ? new[] { "--settings", settings } : Array.Empty<string>()],
            output, timeoutSec: 180);
        int passed = runsettings ? 5 : 4;
        await Assert.That(native.ExitCode).IsEqualTo(0).Because(native.Merged);
        await Assert.That(native.Merged).Contains($"succeeded: {passed}").Because(native.Merged);
        await Assert.That(native.Merged).Contains("skipped: 1").Because(native.Merged);

        var report = Path.Combine(root, "report.json");
        var trace = Path.Combine(root, "trace.jsonl");
        var run = Harness.MutateIn(root, new Dictionary<string, string>
        {
            ["MUTATO_FIXTURE_REQUIRE_SERIAL"] = "1",
            ["MUTATO_TRACE"] = trace,
        },
            "--project", Path.Combine(root, "Target", "Target.csproj"),
            "--test-project", tests, "--test-class", "MSTestSettings.SettingsTests",
            "--workers", "2", "--no-precompile", "--no-html", "--json", report);
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Merged);
        await Assert.That(run.StdOut).Contains("host: mstest").Because(run.Merged);
        await Assert.That(run.StdOut).Contains($"baseline green ({passed} tests)").Because(run.Merged);

        var rows = Harness.ParseReport(report);
        await Assert.That(rows).Contains(m => m.Replacement == "a - b" && m.Status == "Killed").Because(run.Merged);
        await Assert.That(rows).Contains(m => m.Replacement == "10 - 5" && m.Status == "Killed").Because(run.Merged);
        await Assert.That(rows).Contains(
                m => m.Replacement == "n - n" && m.Status == (runsettings ? "Killed" : "Survived"))
            .Because(Harness.RenderRows(rows));

        var add = (string)Harness.ReportMutantNodes(report).Single(m => (string?)m["replacement"] == "a - b")["id"]!;
        await Assert.That(RunTraceTests.Trace.Read(trace).Spans("mutato.warm.run"))
            .Contains(span => span["id"]?.ToString() == add && (int?)span["failed"] > 0
                && (bool?)span["replay_passed"] == true).Because(run.Merged);
    }

    [Test]
    public async Task Missing_project_runsettings_is_not_silently_ignored()
    {
        var root = Harness.CopyFixture("MSTestSettings", "mstest-missing-runsettings");
        var testDir = Path.Combine(root, "Tests");
        File.Delete(Path.Combine(testDir, "testconfig.json"));
        File.Delete(Path.Combine(testDir, "suite settings.runsettings"));

        var run = Harness.MutateIn(root, "--project", Path.Combine(root, "Target", "Target.csproj"),
            "--test-project", Path.Combine(testDir, "Tests.csproj"), "--baseline-only");
        await Assert.That(run.ExitCode).IsNotEqualTo(0).Because(run.Merged);
        await Assert.That(run.Merged).Contains("Cannot load MSTest settings").Because(run.Merged);
        await Assert.That(run.Merged).Contains("suite settings.runsettings").Because(run.Merged);
    }
}
