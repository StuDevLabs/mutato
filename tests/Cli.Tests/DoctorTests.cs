using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// `mutato doctor`'s checks (Doctor): what a test project's resolved packages, its test code and its unmutated
/// baseline pass say about how it will fare under mutation testing.
/// </summary>
public class DoctorTests
{
    static Dictionary<string, Version> Packages(params (string Id, string Version)[] ids) =>
        ids.ToDictionary(p => p.Id, p => Version.Parse(p.Version), StringComparer.OrdinalIgnoreCase);

    static DoctorLevel Worst(IEnumerable<DoctorFinding> findings) => findings.Max(f => f.Level);

    [Test]
    public async Task Xunit_v3_4x_through_its_mtp_package_runs_in_process()
    {
        // xunit.v3.mtp-v2 brings xunit.v3.core.mtp-v2 and xunit.v3.extensibility.core, no xunit.v3.core.
        var found = Doctor.PackageFindings(Packages(
            ("xunit.v3.mtp-v2", "4.0.2"), ("xunit.v3.core.mtp-v2", "4.0.2"), ("xunit.v3.extensibility.core", "4.0.2"),
            ("xunit.analyzers", "2.2.0")));

        await Assert.That(found).HasSingleItem();
        await Assert.That(found[0].Level).IsEqualTo(DoctorLevel.Ok);
        await Assert.That(found[0].Message).Contains("xUnit v3 4.0.2");
    }

    [Test]
    public async Task Xunit_v2_warns_and_without_its_runner_is_a_problem()
    {
        var withRunner = Doctor.PackageFindings(Packages(
            ("xunit.extensibility.core", "2.9.3"), ("xunit.runner.visualstudio", "3.1.0")));
        var without = Doctor.PackageFindings(Packages(("xunit.extensibility.core", "2.9.3")));

        await Assert.That(Worst(withRunner)).IsEqualTo(DoctorLevel.Warn);
        await Assert.That(withRunner.Single(f => f.Level == DoctorLevel.Warn).Fix!).Contains("xUnit v3");
        await Assert.That(Worst(without)).IsEqualTo(DoctorLevel.Problem);
    }

    [Test]
    public async Task Nunit_below_the_in_process_floor_warns()
    {
        var old = Doctor.PackageFindings(Packages(("NUnit", "3.13.3"), ("NUnit3TestAdapter", "4.5.0")));
        var current = Doctor.PackageFindings(Packages(("NUnit", "4.3.2")));

        await Assert.That(Worst(old)).IsEqualTo(DoctorLevel.Warn);
        await Assert.That(Worst(current)).IsEqualTo(DoctorLevel.Ok);
    }

    [Test]
    public async Task Verify_before_19_is_a_problem_before_33_9_a_warning_and_after_fine()
    {
        var old = Doctor.PackageFindings(Packages(("xunit.v3.extensibility.core", "3.1.0"), ("Verify", "18.4.0")));
        var noModes = Doctor.PackageFindings(Packages(("xunit.v3.extensibility.core", "3.1.0"), ("Verify", "33.8.1")));
        var modes = Doctor.PackageFindings(Packages(("xunit.v3.extensibility.core", "3.1.0"), ("Verify", "33.9.0")));

        var problem = old.Single(f => f.Level == DoctorLevel.Problem);
        await Assert.That(problem.Message).StartsWith("Verify 18.4.0");
        // An upgrade across 33 meets Verify's maintenance-fee licence check.
        await Assert.That(problem.Fix!).Contains("SC021");
        var warn = noModes.Single(f => f.Level == DoctorLevel.Warn);
        await Assert.That(warn.Message).Contains(".received");
        await Assert.That(warn.Fix!).Contains("33.9.0");
        await Assert.That(warn.Fix!).DoesNotContain("SC021");
        await Assert.That(Worst(modes)).IsEqualTo(DoctorLevel.Ok);
        await Assert.That(modes.Single(f => f.Message.StartsWith("Verify")).Message).Contains("assert-only");
    }

    [Test]
    public async Task No_framework_is_a_problem_and_not_a_test_project()
    {
        var packages = Packages(("Newtonsoft.Json", "13.0.3"));

        await Assert.That(Worst(Doctor.PackageFindings(packages))).IsEqualTo(DoctorLevel.Problem);
        await Assert.That(Doctor.HasTestFramework(packages)).IsFalse();
        await Assert.That(Doctor.HasTestFramework(Packages(("TUnit.Core", "1.68.4")))).IsTrue();
    }

    [Test]
    public async Task Browser_automation_warns()
    {
        var found = Doctor.PackageFindings(Packages(("TUnit.Core", "1.68.4"), ("Microsoft.Playwright", "1.50.0")));

        await Assert.That(found.Any(f => f.Level == DoctorLevel.Warn && f.Message.Contains("Microsoft.Playwright")))
            .IsTrue();
    }

    [Test]
    public async Task Source_scan_finds_fixed_waits_with_their_lines_and_skips_comments()
    {
        var found = Doctor.SourceFindings([
            ("t/A.cs", "class A {\n  void M() {\n    Thread.Sleep(200);\n    // Thread.Sleep(5);\n  }\n}"),
            ("t/B.fs", "let wait () =\n    System.Threading.Thread.Sleep 10 |> ignore\n    Thread.Sleep(10)\n"),
        ]);

        var sleep = found.Single(f => f.Message.StartsWith("Thread.Sleep", StringComparison.Ordinal));
        await Assert.That(sleep.Level).IsEqualTo(DoctorLevel.Warn);
        // F# calls it without parentheses too.
        await Assert.That(sleep.Message).StartsWith("Thread.Sleep ×3");
        await Assert.That(sleep.Evidence!).IsEquivalentTo(["t/A.cs:3", "t/B.fs:2", "t/B.fs:3"]);
        // Waits and no test token anywhere: the cancellation note.
        await Assert.That(found.Any(f => f.Message.StartsWith("no test cancellation token"))).IsTrue();
    }

    [Test]
    public async Task A_test_token_in_use_drops_the_cancellation_note()
    {
        var found = Doctor.SourceFindings([
            ("t/A.cs", "await Task.Delay(100, TestContext.Current.CancellationToken);"),
        ]);

        await Assert.That(found.Any(f => f.Message.StartsWith("Task.Delay ×1"))).IsTrue();
        await Assert.That(found.Any(f => f.Message.StartsWith("no test cancellation token"))).IsFalse();
    }

    [Test]
    public async Task Categories_are_counted_by_name()
    {
        var found = Doctor.SourceFindings([
            ("t/A.cs", "[Trait(\"Category\", \"Slow\")]\n[Category(\"Slow\")]\n[TestCategory(\"Integration\")]"),
        ]);

        var categories = found.Single(f => f.Message.StartsWith("test categories"));
        await Assert.That(categories.Message).Contains("Integration ×1, Slow ×2");
        await Assert.That(categories.Fix!).Contains("\"exclude-test-categories\": [\"Integration\", \"Slow\"]");
    }

    [Test]
    public async Task Only_a_category_that_sounds_slow_or_external_is_suggested_for_exclusion()
    {
        var found = Doctor.SourceFindings([
            ("t/A.cs", "[Category(\"Parsing\")]\n[Category(\"NetworkLive\")]"),
            ]);
        await Assert.That(found.Single(f => f.Message.StartsWith("test categories")).Fix!)
            .Contains("\"exclude-test-categories\": [\"NetworkLive\"]");

        var plain = Doctor.SourceFindings([("t/A.cs", "[Category(\"Parsing\")]")]);
        await Assert.That(plain.Single(f => f.Message.StartsWith("test categories")).Fix!).DoesNotContain("Parsing");
    }

    [Test]
    public async Task Slow_tests_name_their_classes_for_exclusion()
    {
        var digest = new BaselineDigest("Lib.Tests", 3, 0, 10_000, TimeSpan.FromSeconds(8), 0,
        [
            new CaseTime("Lib.Tests.EndToEnd.Boots", "Lib.Tests.EndToEnd", 6_000),
            new CaseTime("Lib.Tests.Parser.Fast", "Lib.Tests.Parser", 5),
            new CaseTime("Lib.Tests.Slowish.Waits", "Lib.Tests.Slowish", 1_500),
        ], Idempotent: true);

        var found = Doctor.RunFindings(digest);

        var slow = found.Single(f => f.Level == DoctorLevel.Warn);
        await Assert.That(slow.Message).StartsWith("2 test(s) take over 1 s");
        await Assert.That(slow.Fix!).Contains(
            "\"exclude-test-classes\": [\"Lib.Tests.EndToEnd\", \"Lib.Tests.Slowish\"]");
        await Assert.That(slow.Evidence![0]).EndsWith("Lib.Tests.EndToEnd.Boots");
    }

    [Test]
    public async Task A_red_or_leaky_baseline_is_a_problem()
    {
        var red = new BaselineDigest("T", 5, 1, 100, TimeSpan.FromMilliseconds(100), 0, [], Idempotent: null);
        var leaky = red with { Failed = 0, Idempotent = false };

        await Assert.That(Worst(Doctor.RunFindings(red))).IsEqualTo(DoctorLevel.Problem);
        await Assert.That(Doctor.RunFindings(leaky).Any(f => f.Message.StartsWith("a second unmutated run"))).IsTrue();
    }

    [Test]
    public async Task A_long_suite_that_keeps_no_core_busy_mostly_waits()
    {
        var waits = new BaselineDigest("T", 10, 0, 30_000, TimeSpan.FromSeconds(3), 0, [], Idempotent: true);
        var computes = waits with { Cpu = TimeSpan.FromSeconds(28) };

        await Assert.That(Doctor.RunFindings(waits).Any(f => f.Message.StartsWith("the suite mostly waits"))).IsTrue();
        await Assert.That(
            Doctor.RunFindings(computes).Any(f => f.Message.StartsWith("the suite mostly waits"))).IsFalse();
    }

    [Test]
    public async Task Assets_packages_take_the_highest_version_and_drop_prerelease_tags()
    {
        const string assets = """
            { "version": 3, "libraries": {
                "Verify/31.0.0-beta.2": { "type": "package" },
                "NUnit/4.2.0": { "type": "package" },
                "NUnit/4.3.2": { "type": "package" },
                "Lib/1.0.0": { "type": "project" } } }
            """;

        var packages = DoctorCommand.PackagesFromAssets(assets).All;

        await Assert.That(packages["verify"]).IsEqualTo(new Version(31, 0, 0));
        await Assert.That(packages["NUnit"]).IsEqualTo(new Version(4, 3, 2));
        await Assert.That(packages.ContainsKey("Lib")).IsFalse();
    }

    // A project that uses NUnit on .NET Framework and xUnit on .NET, as its restore writes it.
    const string TwoFrameworkAssets = """
        { "version": 3,
          "targets": {
            ".NETFramework,Version=v4.7.2": { "NUnit/3.11.0": { "type": "package" }, "NUnit3TestAdapter/3.12.0": { "type": "package" } },
            "net8.0": { "xunit.core/2.3.1": { "type": "package" }, "xunit.runner.visualstudio/2.3.1": { "type": "package" } },
            "net8.0/linux-x64": { "xunit.core/2.3.1": { "type": "package" } },
            ".NETCoreApp,Version=v3.1": { "xunit.core/2.2.0": { "type": "package" } } },
          "libraries": {
            "NUnit/3.11.0": { "type": "package" }, "NUnit3TestAdapter/3.12.0": { "type": "package" },
            "xunit.core/2.2.0": { "type": "package" }, "xunit.core/2.3.1": { "type": "package" },
            "xunit.runner.visualstudio/2.3.1": { "type": "package" } },
          "project": { "restore": { "originalTargetFrameworks": ["net472", "net8.0", "netcoreapp3.1"] } } }
        """;

    [Test]
    public async Task Packages_are_read_for_each_target_framework()
    {
        var assets = DoctorCommand.PackagesFromAssets(TwoFrameworkAssets);

        await Assert.That(assets.Frameworks).IsEquivalentTo(new[] { "net472", "net8.0", "netcoreapp3.1" });
        await Assert.That(assets.For("net8.0").Keys).IsEquivalentTo(new[]
        {
            "xunit.core",
            "xunit.runner.visualstudio"
        });
        await Assert.That(assets.For("net472").Keys).IsEquivalentTo(new[] { "NUnit", "NUnit3TestAdapter" });
        await Assert.That(assets.For("netcoreapp3.1")["xunit.core"]).IsEqualTo(new Version(2, 2, 0));
        await Assert.That(assets.For("net9.0")).IsSameReferenceAs(assets.All);
    }

    [Test]
    public async Task Only_the_framework_a_run_would_build_for_is_reported_on()
    {
        using var dir = new TempRepo();
        var suite = dir.Write("App.Tests/App.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFrameworks>net472;net8.0;netcoreapp3.1</TargetFrameworks></PropertyGroup>
            </Project>
            """);
        dir.Write("App.Tests/obj/project.assets.json", TwoFrameworkAssets);
        var output = new StringWriter();

        var exit = await DoctorCommand.RunAsync(dir.Path, null, [suite], null, run: false, noRestore: true, plain: true,
            output, TimeProvider.System);

        await Assert.That(exit).IsEqualTo(ExitCodes.Completed);
        await Assert.That(output.ToString()).Contains(
            $"{Path.Combine("App.Tests", "App.Tests.csproj")} (as net8.0, of net472;net8.0;netcoreapp3.1)");
        await Assert.That(output.ToString()).Contains("xUnit v2 2.3.1");
        await Assert.That(output.ToString()).DoesNotContain("NUnit");
        await Assert.That(output.ToString()).DoesNotContain("more than one test framework");
    }

    [Test]
    public async Task Frameworks_keep_the_order_the_project_declares_them_in()
    {
        // With a platform on each, a run takes the first; the restore lists them sorted.
        using var dir = new TempRepo();
        var suite = dir.Write("App.Tests/App.Tests.csproj", """
            <Project>
              <PropertyGroup><TargetFrameworks>net8.0-windows7.0;net6.0-windows7.0</TargetFrameworks></PropertyGroup>
            </Project>
            """);
        dir.Write("App.Tests/obj/project.assets.json", """
            { "version": 3,
              "targets": {
                "net6.0-windows7.0": { "NUnit/3.11.0": { "type": "package" } },
                "net8.0-windows7.0": { "xunit.core/2.3.1": { "type": "package" }, "xunit.runner.visualstudio/2.3.1": { "type": "package" } } },
              "project": { "restore": { "originalTargetFrameworks": ["net6.0-windows7.0", "net8.0-windows7.0"] } } }
            """);
        var output = new StringWriter();

        await DoctorCommand.RunAsync(dir.Path, null, [suite], null, run: false, noRestore: true, plain: true, output,
            TimeProvider.System);

        await Assert.That(output.ToString()).Contains(
            "(as net8.0-windows7.0, of net8.0-windows7.0;net6.0-windows7.0)");
        await Assert.That(output.ToString()).Contains("xUnit v2 2.3.1");
    }

    [Test]
    public async Task A_suite_that_is_not_restored_still_decides_the_framework_the_suites_share()
    {
        using var dir = new TempRepo();
        var suite = dir.Write("App.Tests/App.Tests.csproj", """
            <Project>
              <PropertyGroup><TargetFrameworks>net472;net8.0;netcoreapp3.1</TargetFrameworks></PropertyGroup>
            </Project>
            """);
        dir.Write("App.Tests/obj/project.assets.json", TwoFrameworkAssets);
        var unrestored = dir.Write("Old.Tests/Old.Tests.csproj", """
            <Project>
              <PropertyGroup><TargetFramework>netcoreapp3.1</TargetFramework></PropertyGroup>
            </Project>
            """);
        var output = new StringWriter();

        await DoctorCommand.RunAsync(dir.Path, null, [suite, unrestored], null, run: false, noRestore: true,
            plain: true, output, TimeProvider.System);

        await Assert.That(output.ToString()).Contains("(as netcoreapp3.1, of net472;net8.0;netcoreapp3.1)");
        await Assert.That(output.ToString()).Contains("packages not read");
    }

    sealed class TempRepo : IDisposable
    {
        public string Path
        {
            get;
        } = Directory.CreateTempSubdirectory("mutato-doctor-").FullName;

        public string Write(string relative, string text)
        {
            var file = System.IO.Path.Combine(Path, relative);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
            return file;
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
