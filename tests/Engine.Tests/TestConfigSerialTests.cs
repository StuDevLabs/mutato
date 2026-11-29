using System.Text.RegularExpressions;

namespace Engine.Tests;

/// <summary>
/// #679: an xUnit v3 suite on Microsoft.Testing.Platform keeps its runner settings in testconfig.json's "xUnit"
/// section, and the in-process xUnit hosts read only xunit.runner.json, so Humanizer's collections ran in parallel and
/// its baseline went red. The fixture turns collection parallelism off only in testconfig.json and races two
/// collections on a static: a host that ignores it fails the baseline warm, and kills the cold survivor spuriously.
/// Each case runs on a copy, so the 4.x case can move the suite to xUnit 4 (the in-process driver) in place.
/// Revert check: loading xunit.runner.json alone again (ConfigReader_Json.Load) turns both xunit-host cases red.
/// </summary>
[NotInParallel("fixture:TestConfigSerial")]
public class TestConfigSerialTests
{
    [Test]
    [Arguments("3.2.2", null)]
    [Arguments("4.0.2", null)]
    [Arguments("3.2.2", "mtp")]
    public async Task Testconfig_settings_hold_warm_and_cold(string xunit, string? host)
    {
        var root = Harness.CopyFixture("TestConfigSerial", $"testconfig-serial-{xunit}-{host ?? "auto"}");
        var testsProj = Path.Combine(root, "TestConfigSerial.Tests", "TestConfigSerial.Tests.csproj");
        var csproj = File.ReadAllText(testsProj);
        var moved = Regex.Replace(
            csproj,
            "<XunitVersion>[^<]+</XunitVersion>",
            $"<XunitVersion>{xunit}</XunitVersion>");
        await Assert.That(moved).Contains($"<XunitVersion>{xunit}</XunitVersion>");
        File.WriteAllText(testsProj, moved);

        // The suite's own runner (MTP, which reads testconfig.json) is green: the fixture is honest.
        var build = Harness.DotNet(root, "build", testsProj);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because("pristine build failed:\n" + build.Merged);
        var testsDir = Path.Combine(root, "TestConfigSerial.Tests", "bin", "Debug", "net10.0");
        await Assert
            .That(File.Exists(Path.Combine(testsDir, "TestConfigSerial.Tests.testconfig.json")))
            .IsTrue()
            .Because("the build did not copy testconfig.json beside the tests");
        await Assert.That(File.Exists(Path.Combine(testsDir, "xunit.runner.json"))).IsFalse();
        var own = Harness.Run("dotnet", ["exec", Path.Combine(testsDir, "TestConfigSerial.Tests.dll")], testsDir,
            timeoutSec: 180);
        await Assert.That(own.ExitCode).IsEqualTo(0).Because("the suite's own MTP run failed:\n" + own.Merged);

        var report = Path.Combine(Harness.ScratchDir($"testconfig-serial-{xunit}-{host ?? "auto"}-out"), "report.json");
        string[] args =
        [
            "--project", Path.Combine(root, "TestConfigSerial", "TestConfigSerial.csproj"),
            "--tests-project", testsProj,
            "--json", report,
            "--workers", "2",
        ];
        var r = Harness.MutateIn(root, host is null ? args : [.. args, "--host", host]);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green (5 tests)").Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);

        var rows = Harness.ParseReport(report);
        // Warm: Add is pinned.
        await Assert.That(rows).Contains(m => m.Replacement == "a - b" && m.Status == "Killed").Because(r.Merged);
        // Cold (.cctor): a one-shot replay of the whole suite, gate collections included.
        await Assert.That(rows).Contains(m => m.Replacement == "10 - 5" && m.Status == "Killed").Because(r.Merged);
        var seed = rows.Where(m => m.Line == 11 && m.File.EndsWith("Config.cs")).ToList();
        await Assert.That(seed).IsNotEmpty().Because(Harness.RenderRows(rows));
        await Assert
            .That(seed.All(m => m.Status == "Survived"))
            .IsTrue()
            .Because("a cold run that raced the gate collections killed Seed's survivors:\n" + Harness.RenderRows(rows));
    }

    /// <summary>A setting the hosts read must also be applied: with failSkips set, the suite's own runner fails a
    /// skipped test, so the baseline must too, on the 3.x host as on the 4.x driver. Revert check: the 3.x sink
    /// recording a skip as a non-verdict again leaves its baseline green.</summary>
    [Test]
    [Arguments("3.2.2")]
    [Arguments("4.0.2")]
    public async Task A_skip_fails_the_baseline_when_testconfig_sets_failSkips(string xunit)
    {
        var root = Harness.CopyFixture("TestConfigSerial", $"testconfig-failskips-{xunit}");
        var testsDir = Path.Combine(root, "TestConfigSerial.Tests");
        var testsProj = Path.Combine(testsDir, "TestConfigSerial.Tests.csproj");
        File.WriteAllText(testsProj, Regex.Replace(File.ReadAllText(testsProj),
            "<XunitVersion>[^<]+</XunitVersion>", $"<XunitVersion>{xunit}</XunitVersion>"));
        File.WriteAllText(Path.Combine(testsDir, "testconfig.json"),
            """{ "xUnit": { "parallelizeTestCollections": false, "failSkips": true } }""");
        File.WriteAllText(Path.Combine(testsDir, "SkippedTests.cs"), """
            namespace TestConfigSerial.Tests;

            public class SkippedTests
            {
                [Fact(Skip = "not yet")]
                public void Not_yet() { }
            }
            """);

        var r = Harness.MutateIn(root,
            "--project", Path.Combine(root, "TestConfigSerial", "TestConfigSerial.csproj"),
            "--tests-project", testsProj,
            "--baseline-only");

        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert.That(r.StdOut).Contains("baseline NOT green").Because(r.Merged);
        await Assert.That(r.Merged).Contains("skipped, with failSkips set: not yet").Because(r.Merged);
    }
}
