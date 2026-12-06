using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// #828: SageFs's integration tests start the SageFs host from its conventional output path,
/// bin/Debug/net11.0/SageFs. Mutato builds every project into bin/mutato-Debug/, so on a fresh clone
/// 501 tests failed at the baseline and the report named 7 of them, with no word on why. A red
/// baseline whose failures name a missing bin/&lt;config&gt;/ path that mutato built under
/// bin/mutato-&lt;config&gt;/ says so, and failures that mostly share a tag or a class say that in one line.
/// </summary>
public class BaselineFailureHintTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-baseline-hint-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    string Touch(string relative, string content = "")
    {
        var path = Path.Combine(dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    // SageFs dd09e94's failure detail, verbatim apart from the clone root and the job's temp dir.
    string SageFsFailure(string test = "Confirming build keeps the REPL") =>
        $"[Integration] {test}.WHY — a confirming build used to replace the worker, and a binding made in the REPL "
        + $"went with it — An error occurred trying to start process '{dir}/SageFs/bin/Debug/net11.0/SageFs' with "
        + $"working directory '{dir}/SageFs.Tests/fixtures/ConfirmKeepsReplFixture'. No such file or directory";

    // The test project references the host, so a plain build of it writes the host's bin/Debug/.
    string SageFsLayout()
    {
        Touch("SageFs/SageFs.fsproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        Touch("SageFs/bin/mutato-Debug/net11.0/SageFs");
        return Touch("SageFs.Tests/SageFs.Tests.fsproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="../SageFs/SageFs.fsproj" />
              </ItemGroup>
            </Project>
            """);
    }

    static readonly string HostPath = Path.Combine("SageFs", "bin", "Debug", "net11.0", "SageFs");

    [Test]
    public async Task A_test_that_starts_a_sibling_from_bin_config_names_the_project_the_redirect_and_the_way_out()
    {
        var tests = SageFsLayout();

        var hint = BaselineFailures.OutputRedirectHint([SageFsFailure()], "Debug", dir, tests);

        await Assert.That(hint).IsNotNull();
        // Which project, where the tests looked, where mutato built it, and what to do.
        await Assert.That(hint!).Contains("SageFs.fsproj");
        await Assert.That(hint).Contains(HostPath);
        await Assert.That(hint).Contains(Path.Combine("SageFs", "bin", "mutato-Debug", "net11.0", "SageFs"));
        await Assert.That(hint).Contains(
            "dotnet build " + Path.Combine("SageFs.Tests", "SageFs.Tests.fsproj") + " -c Debug");
        await Assert.That(hint).Contains("--exclude-test-class");
        // A plain build gets them past the baseline, but what they start is then the user's own build.
        await Assert.That(hint).Contains("unmutated");
    }

    [Test]
    public async Task Each_missing_path_is_named_once_however_many_tests_look_for_it()
    {
        var tests = SageFsLayout();

        var hint = BaselineFailures.OutputRedirectHint(
            [SageFsFailure("one"), SageFsFailure("two"), SageFsFailure("three")], "Debug", dir, tests);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!.Split('\n').Count(l => l.TrimEnd().EndsWith(HostPath, StringComparison.Ordinal)))
            .IsEqualTo(1).Because(hint);
    }

    [Test]
    public async Task No_hint_when_the_path_exists_or_mutato_built_nothing_there()
    {
        var tests = SageFsLayout();
        // SharpYaml's variant: the tests want a project mutato never builds.
        var unbuilt = $"Smoke — Could not find file '{dir}/Smoke/bin/Debug/net10.0/Smoke.dll'.";
        await Assert.That(BaselineFailures.OutputRedirectHint([unbuilt], "Debug", dir, tests)).IsNull();

        // A failure that merely mentions a bin/Debug/ path the user already built.
        Touch("SageFs/bin/Debug/net11.0/SageFs");
        await Assert.That(BaselineFailures.OutputRedirectHint([SageFsFailure()], "Debug", dir, tests)).IsNull();
    }

    [Test]
    public async Task No_hint_when_the_failures_name_no_bin_config_path()
    {
        var tests = SageFsLayout();

        await Assert.That(BaselineFailures.OutputRedirectHint(
            ["Add_pins_sum — Expected 5 but found 6"], "Debug", dir, tests)).IsNull();
    }

    [Test]
    public async Task A_relative_process_path_resolves_against_the_test_process_working_directory()
    {
        // Process.Start names the file as given; the suite's worker runs in the test output folder, which sits at the
        // same depth under bin/mutato-Debug/ as under bin/Debug/.
        var tests = SageFsLayout();
        var workingDirectory = Path.Combine(dir, "SageFs.Tests", "bin", "mutato-Debug", "net11.0");
        var failure = "[Integration] starts the host — An error occurred trying to start process "
            + "'../../../../SageFs/bin/Debug/net11.0/SageFs' with working directory '/somewhere'. No such file or directory";

        var hint = BaselineFailures.OutputRedirectHint([failure], "Debug", dir, tests, workingDirectory);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains(HostPath);
    }

    [Test]
    public async Task An_owner_with_several_projects_keeps_its_folder_in_the_build_command()
    {
        // Neither project is referenced by the tests, so the hint can't fold it into the test project's build, and a
        // bare `dotnet build -c Debug` from the repository root builds the wrong thing or nothing.
        var tests = SageFsLayout();
        Touch("Tools/A.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        Touch("Tools/B.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        Touch("Tools/bin/mutato-Debug/net10.0/Tool.dll");
        var failure = $"Tool — Could not find file '{dir}/Tools/bin/Debug/net10.0/Tool.dll'.";

        var hint = BaselineFailures.OutputRedirectHint([failure], "Debug", dir, tests);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains("dotnet build " + Path.Combine("Tools", "<project>") + " -c Debug")
            .Because(hint);
        await Assert.That(hint).Contains("A.csproj, B.csproj").Because(hint);
    }

    [Test]
    public async Task A_tagged_name_with_dots_is_not_read_as_a_class()
    {
        // No class from the host and opaque uids: "[Integration] Server.start case 0" would read as class
        // "[Integration] Server", tie with the tag, and win with an exclusion that matches nothing.
        var cov = Path.Combine(dir, "cov", "cov.tsv");
        Directory.CreateDirectory(Path.GetDirectoryName(cov)!);
        File.WriteAllText(cov, "");
        var uids = Enumerable.Range(0, 16).Select(i => $"{i:x8}").ToList();
        File.WriteAllLines(cov + ".names", uids.Select((u, i) => $"{u}\t[Integration] Server.start case {i}"));
        File.WriteAllLines(cov + ".failed", uids.Select(u => $"{u}\t"));

        var lines = BaselineFailures.Explain(cov, failedCount: 16, named: 10, "Debug", dir, null, isolated: true);

        await Assert.That(lines).IsEquivalentTo(["  all 16 failures are [Integration] tests"]);
    }

    static IReadOnlyList<BaselineFailures.FailedTest> Failed(int count, Func<int, string> name, string? cls = null) =>
        [.. Enumerable.Range(0, count).Select(i => new BaselineFailures.FailedTest(name(i), cls))];

    [Test]
    public async Task Most_failures_sharing_a_leading_tag_say_so_in_one_line()
    {
        // SageFs: 499 of the 501 are [Integration]; the other two fail on their own.
        var failed = Failed(499, i => $"[Integration] case {i}.WHY — it runs the real daemon")
            .Concat(Failed(2, i => $"ExpectoExecutor reflected bodies.case {i}"))
            .ToList();

        var line = BaselineFailures.SharedGroup(failed, failedCount: 501, named: 10);

        await Assert.That(line).IsEqualTo("  499 of 501 failures are [Integration] tests");
    }

    [Test]
    public async Task Failures_all_in_one_class_name_it_and_the_flag_that_leaves_it_out()
    {
        var failed = Failed(12, i => $"Reads_sibling_output({i})", "Fixture.Tests.SiblingOutputTests");

        var line = BaselineFailures.SharedGroup(failed, failedCount: 12, named: 10);

        await Assert.That(line).IsEqualTo(
            "  all 12 failures are in Fixture.Tests.SiblingOutputTests (--exclude-test-class Fixture.Tests.SiblingOutputTests)");
    }

    [Test]
    public async Task Failures_past_the_listed_uids_say_which_ones_were_counted()
    {
        // The worker lists the first 1000 failed tests; the rest are only counted.
        var failed = Failed(1000, i => $"[Integration] case {i}");

        var line = BaselineFailures.SharedGroup(failed, failedCount: 4000, named: 10);

        await Assert.That(line).IsEqualTo("  all of the first 1000 of 4000 failures are [Integration] tests");
    }

    [Test]
    public async Task No_line_when_the_failures_spread_or_the_list_already_names_them_all()
    {
        var spread = Failed(6, i => $"[Integration] case {i}", "A")
            .Concat(Failed(6, i => $"[Unit] case {i}", "B"))
            .ToList();
        await Assert.That(BaselineFailures.SharedGroup(spread, failedCount: 12, named: 10)).IsNull();

        var few = Failed(8, i => $"[Integration] case {i}");
        await Assert.That(BaselineFailures.SharedGroup(few, failedCount: 8, named: 10)).IsNull();

        await Assert.That(BaselineFailures.SharedGroup([], failedCount: 50, named: 10)).IsNull();
    }

    [Test]
    public async Task The_report_reads_the_coverage_pass_files()
    {
        var tests = SageFsLayout();
        var cov = Path.Combine(dir, "cov", "cov.tsv");
        Directory.CreateDirectory(Path.GetDirectoryName(cov)!);
        File.WriteAllText(cov, "");
        var uids = Enumerable.Range(0, 14).Select(i => $"uid{i}").ToList();
        File.WriteAllLines(cov + ".names", uids.Select((u, i) => $"{u}\t[Integration] case {i}"));
        File.WriteAllLines(cov + ".failed", uids.Select(u => $"{u}\t"));
        File.WriteAllLines(cov + ".fail", uids.Select(u => SageFsFailure(u)));

        var lines = BaselineFailures.Explain(cov, failedCount: 14, named: 10, "Debug", dir, tests, isolated: true);

        await Assert.That(lines[0]).IsEqualTo("  all 14 failures are [Integration] tests");
        await Assert.That(string.Join('\n', lines)).Contains(HostPath);

        // Under --shared-output mutato builds into bin/Debug/ itself: a stale bin/mutato-Debug/ means nothing.
        var shared = BaselineFailures.Explain(cov, failedCount: 14, named: 10, "Debug", dir, tests, isolated: false);
        await Assert.That(string.Join('\n', shared)).DoesNotContain(HostPath);
    }
}
