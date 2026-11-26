using System.Text.Json;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// `mutato init` asks for targets, then suites (ADR 0002, #633): the two lists and what they check by default, the
/// non-terminal and <c>--yes</c> answers, a Stryker config's test-projects as the second list's default, and the
/// config init writes (a plain string for one value, an array for several). The checklist itself is driven through
/// its state (<see cref="MultiSelect"/>), not a terminal.
/// </summary>
public class InitSelectionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mutato-init-select-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    /// <summary>A project at <c>relDir/name.csproj</c>; a name ending in Tests makes it a test project.</summary>
    private string Project(string relDir, string name, params string[] refs)
    {
        var p = Path.Combine(_root, relDir, $"{name}.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var items = string.Concat(refs.Select(r =>
            $"<ProjectReference Include=\"{Path.GetRelativePath(Path.GetDirectoryName(p)!, r)}\" />"));
        File.WriteAllText(p,
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>{items}</ItemGroup>
            </Project>
            """);
        return p;
    }

    private static string Names(IEnumerable<string> paths) =>
        string.Join(", ", paths.Select(Path.GetFileNameWithoutExtension));

    private static string Names(IEnumerable<ProjectDiscovery.Suite> suites) => Names(suites.Select(s => s.Path));

    // --- List 1 and list 2 defaults ---------------------------------------------------------------

    /// <summary>The plain shape: Foo.Tests is named for Foo, and reaches Foo.Abstractions only through it.</summary>
    [Test]
    public async Task A_suite_named_for_its_target_checks_that_target_and_itself()
    {
        var abstractions = Project("src/Foo.Abstractions", "Foo.Abstractions");
        var foo = Project("src/Foo", "Foo", abstractions);
        Project("test/Foo.Tests", "Foo.Tests", foo);

        var lists = ProjectDiscovery.InitLists(_root);

        await Assert.That(Names(lists.Targets)).IsEqualTo("Foo, Foo.Abstractions");
        await Assert.That(Names(lists.DefaultTargets)).IsEqualTo("Foo");
        await Assert.That(Names(lists.DefaultSuites(lists.DefaultTargets))).IsEqualTo("Foo.Tests");
        // Choosing only the project it reaches indirectly still gets a suite: the one that reaches it.
        await Assert.That(Names(lists.DefaultSuites([abstractions]))).IsEqualTo("Foo.Tests");
    }

    /// <summary>#570's FluentValidation shape: the suite named for the library reaches it only through the DI
    /// extensions. Named for it, so checked; a suite that reaches it through the same sibling without the name is
    /// listed unchecked.</summary>
    [Test]
    public async Task A_suite_that_reaches_a_chosen_target_only_indirectly_is_listed_unchecked()
    {
        var fv = Project("src/FluentValidation", "FluentValidation");
        var di = Project(
            "src/FluentValidation.DependencyInjectionExtensions",
            "FluentValidation.DependencyInjectionExtensions",
            fv);
        Project("src/FluentValidation.Tests", "FluentValidation.Tests", di);
        Project("src/Web.Tests", "Web.Tests", di);

        var lists = ProjectDiscovery.InitLists(_root);

        await Assert.That(Names(lists.DefaultTargets)).IsEqualTo("FluentValidation");
        await Assert.That(Names(lists.SuitesFor([fv]))).IsEqualTo("FluentValidation.Tests, Web.Tests");
        await Assert.That(Names(lists.DefaultSuites([fv]))).IsEqualTo("FluentValidation.Tests");
        // Both reference the DI project directly: choosing it checks both.
        await Assert.That(Names(lists.DefaultSuites([di]))).IsEqualTo("FluentValidation.Tests, Web.Tests");
    }

    [Test]
    public async Task Two_suites_for_one_target_are_both_checked_plainest_first()
    {
        var foo = Project("src/Foo", "Foo");
        Project("test/Foo.IntegrationTests", "Foo.IntegrationTests", foo);
        Project("test/Foo.Tests", "Foo.Tests", foo);
        Project("test/Foo.Benchmarks.Tests", "Foo.Benchmarks.Tests", foo);

        var lists = ProjectDiscovery.InitLists(_root);

        await Assert.That(Names(lists.Targets)).IsEqualTo("Foo");
        // The benchmark is offered, never checked (#614).
        await Assert.That(Names(lists.SuitesFor([foo]))).IsEqualTo(
            "Foo.Benchmarks.Tests, Foo.IntegrationTests, Foo.Tests");
        await Assert.That(Names(lists.DefaultSuites([foo]))).IsEqualTo("Foo.Tests, Foo.IntegrationTests");
    }

    [Test]
    public async Task With_no_suite_named_for_a_target_the_top_ranked_pairs_target_is_checked()
    {
        var foo = Project("src/Foo", "Foo");
        var bar = Project("src/Bar", "Bar");
        Project("test/All.Tests", "All.Tests", foo, bar);
        Project("test/Bar.Unit", "Bar.Unit", bar); // no test name, no test package: not a suite

        var lists = ProjectDiscovery.InitLists(_root);

        await Assert.That(Names(lists.Targets)).IsEqualTo("Bar, Foo");
        await Assert.That(lists.DefaultTargets.Count).IsEqualTo(1);
        await Assert.That(Names(lists.DefaultSuites(lists.DefaultTargets))).IsEqualTo("All.Tests");
    }

    [Test]
    public async Task Named_test_projects_check_the_targets_they_are_named_for()
    {
        var foo = Project("src/Foo", "Foo");
        var bar = Project("src/Bar", "Bar", foo);
        var barTests = Project("test/Bar.Tests", "Bar.Tests", bar);
        Project("test/Foo.Tests", "Foo.Tests", foo);

        var lists = ProjectDiscovery.InitLists(_root, [barTests]);

        await Assert.That(Names(lists.Targets)).IsEqualTo("Bar, Foo");
        await Assert.That(Names(lists.Suites)).IsEqualTo("Bar.Tests");
        await Assert.That(Names(lists.DefaultTargets)).IsEqualTo("Bar");
    }

    // --- --yes, no terminal, Stryker --------------------------------------------------------------

    /// <summary>A target two suites test, and a second target one of them reaches: a real choice.</summary>
    private (string Foo, string Bar, string FooTests, string FooIntegration) TwoSuitesRepo()
    {
        var foo = Project("src/Foo", "Foo");
        var bar = Project("src/Bar", "Bar");
        var fooTests = Project("test/Foo.Tests", "Foo.Tests", foo);
        var integration = Project("test/Foo.IntegrationTests", "Foo.IntegrationTests", foo, bar);
        return (foo, bar, fooTests, integration);
    }

    [Test]
    public async Task Without_a_terminal_the_defaults_are_printed_as_one_command_with_the_table()
    {
        TwoSuitesRepo();
        var err = new StringWriter();

        var picked = ProjectPicker.ResolveSets(_root, null, null, plain: true, err, flags: " --hooks");

        await Assert.That(picked).IsNull();
        var text = err.ToString();
        await Assert.That(text).Contains(
            "  mutato init --project src/Foo/Foo.csproj --tests-project test/Foo.Tests/Foo.Tests.csproj "
            + "--tests-project test/Foo.IntegrationTests/Foo.IntegrationTests.csproj --hooks");
        // The table to edit it from: what each suite reaches, defaults starred, and the target left out.
        await Assert.That(text).Contains("Foo.IntegrationTests*, Foo.Tests*");
        await Assert.That(text).Contains("Bar, Foo*");
        await Assert.That(text).Contains("    src/Bar/Bar.csproj");
    }

    [Test]
    public async Task Yes_takes_the_defaults_without_asking()
    {
        var (foo, _, fooTests, integration) = TwoSuitesRepo();

        var picked = ProjectPicker.ResolveSets(_root, null, null, plain: true, new StringWriter(), yes: true);

        await Assert.That(picked!.How).IsEqualTo(ProjectPicker.How.TookDefaults);
        await Assert.That(picked.Targets).IsEquivalentTo([foo]);
        await Assert.That(string.Join(", ", picked.Suites)).IsEqualTo($"{fooTests}, {integration}");
    }

    [Test]
    public async Task One_target_and_one_suite_never_ask()
    {
        var abstractions = Project("src/Foo.Abstractions", "Foo.Abstractions");
        var foo = Project("src/Foo", "Foo", abstractions);
        var tests = Project("test/Foo.Tests", "Foo.Tests", foo);

        var picked = ProjectPicker.ResolveSets(_root, null, null, plain: true, new StringWriter());

        await Assert.That(picked!.How).IsEqualTo(ProjectPicker.How.Settled);
        await Assert.That(picked.Targets).IsEquivalentTo([foo]);
        await Assert.That(picked.Suites).IsEquivalentTo([tests]);
    }

    [Test]
    public async Task An_explicit_project_skips_the_first_list()
    {
        var (_, bar, _, integration) = TwoSuitesRepo();

        var picked = ProjectPicker.ResolveSets(_root, ["src/Bar/Bar.csproj"], null, plain: true, new StringWriter());

        await Assert.That(picked!.Targets).IsEquivalentTo([bar]);
        await Assert.That(picked.Suites).IsEquivalentTo([integration]);
    }

    [Test]
    public async Task A_project_no_suite_reaches_is_refused_when_several_are_given()
    {
        TwoSuitesRepo();
        Project("src/Lonely", "Lonely");
        var err = new StringWriter();

        var picked = ProjectPicker.ResolveSets(_root, ["src/Foo/Foo.csproj", "src/Lonely/Lonely.csproj"], null,
            plain: true, err);

        await Assert.That(picked).IsNull();
        await Assert.That(err.ToString()).Contains("references Lonely.csproj");
    }

    /// <summary>The issue's Stryker case: several test-projects that all reach the target are the second list's
    /// default, taken under --yes and printed without a terminal.</summary>
    [Test]
    public async Task A_stryker_configs_test_projects_are_the_second_lists_default()
    {
        var foo = Project("src/Foo", "Foo");
        var web = Project("src/Foo.Web", "Foo.Web", foo);
        var fooTests = Project("test/Foo.Tests", "Foo.Tests", foo);
        Project("test/Foo.Slow.Tests", "Foo.Slow.Tests", foo);
        var webTests = Project("test/Foo.Web.Tests", "Foo.Web.Tests", web);
        // Foo.Web.Tests is named for Foo.Web, so Stryker's project keeps the first list to Foo.
        var hint = new ProjectPicker.StrykerHint("Foo.csproj", [webTests, fooTests]);

        var err = new StringWriter();
        await Assert.That(ProjectPicker.ResolveSets(_root, null, null, plain: true, err, hint)).IsNull();
        await Assert.That(err.ToString()).Contains(
            "mutato init --project src/Foo/Foo.csproj --tests-project test/Foo.Tests/Foo.Tests.csproj "
            + "--tests-project test/Foo.Web.Tests/Foo.Web.Tests.csproj");

        var picked = ProjectPicker.ResolveSets(_root, null, null, plain: true, new StringWriter(), hint, yes: true);
        await Assert.That(string.Join(", ", picked!.Suites)).IsEqualTo($"{fooTests}, {webTests}");

        // Without its test-projects the direct reference is checked and the indirect one isn't.
        var plainDefaults = ProjectPicker.ResolveSets(_root, null, null, plain: true, new StringWriter(),
            new ProjectPicker.StrykerHint("Foo.csproj", []), yes: true);
        await Assert.That(Names(plainDefaults!.Suites)).IsEqualTo("Foo.Tests, Foo.Slow.Tests");
    }

    [Test]
    public async Task Init_with_a_stryker_config_naming_several_suites_writes_them_under_yes_and_refuses_without()
    {
        var foo = Project("src/Foo", "Foo");
        var web = Project("src/Foo.Web", "Foo.Web", foo);
        Project("test/Foo.Tests", "Foo.Tests", foo);
        Project("test/Foo.Slow.Tests", "Foo.Slow.Tests", foo);
        Project("test/Foo.Web.Tests", "Foo.Web.Tests", web);
        File.WriteAllText(Path.Combine(_root, "stryker-config.json"),
            """
            { "stryker-config": { "project": "Foo.csproj", "test-projects": [
                "test/Foo.Web.Tests/Foo.Web.Tests.csproj", "test/Foo.Tests/Foo.Tests.csproj" ] } }
            """);

        var refused = InitCommand.Run(
            null,
            null,
            null,
            false,
            plain: true,
            cwd: _root,
            stryker: InitCommand.StrykerMode.Import);
        await Assert.That(refused).IsEqualTo(1);
        await Assert.That(File.Exists(ConfigPath)).IsFalse();

        var exit = InitCommand.Run(null, null, null, false, plain: true, cwd: _root, stryker: InitCommand.StrykerMode.Import,
            yes: true);

        await Assert.That(exit).IsEqualTo(0);
        var (project, tests) = Written();
        await Assert.That(project).IsEqualTo("\"src/Foo/Foo.csproj\"");
        await Assert.That(tests).IsEqualTo(
            "[\"test/Foo.Tests/Foo.Tests.csproj\",\"test/Foo.Web.Tests/Foo.Web.Tests.csproj\"]");
    }

    [Test]
    /// <summary>Stryker's globs are relative to its one project's folder, and files scopes every target of a run: with
    /// several targets, globs anchored on one would leave the others with no mutants, so they aren't mapped at all.
    /// </summary>
    public async Task With_several_targets_the_stryker_globs_are_not_mapped()
    {
        TwoSuitesRepo();

        int Init(string strykerJson)
        {
            File.WriteAllText(Path.Combine(_root, "stryker-config.json"), strykerJson);
            if (File.Exists(ConfigPath))
            {
                File.Delete(ConfigPath);
            }
            return InitCommand.Run(["src/Foo/Foo.csproj", "src/Bar/Bar.csproj"], null, null, false, plain: true, cwd: _root,
                stryker: InitCommand.StrykerMode.Import, yes: true);
        }

        await Assert.That(
            Init("""{ "stryker-config": { "project": "Bar.csproj", "mutate": ["Retry/*.cs"] } }""")).IsEqualTo(0);
        await Assert.That(MutationConfig.Load(null, _root, out _).Files).IsNull();

        await Assert.That(Init("""{ "stryker-config": { "mutate": ["Retry/*.cs"] } }""")).IsEqualTo(0);
        await Assert.That(MutationConfig.Load(null, _root, out _).Files).IsNull();
    }

    // --- What init writes -------------------------------------------------------------------------

    private string ConfigPath => Path.Combine(_root, ".mutato", "config.json");

    // The project and tests-project values as written, compact JSON.
    private (string Project, string Tests) Written()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return (Compact(doc.RootElement.GetProperty("project")), Compact(doc.RootElement.GetProperty("tests-project")));

        static string Compact(JsonElement e) => JsonSerializer.Serialize(e);
    }

    [Test]
    public async Task Init_writes_a_plain_string_for_one_value()
    {
        var foo = Project("src/Foo", "Foo");
        Project("test/Foo.Tests", "Foo.Tests", foo);

        await Assert.That(InitCommand.Run(null, null, null, false, plain: true, cwd: _root)).IsEqualTo(0);

        await Assert.That(Written()).IsEqualTo(("\"src/Foo/Foo.csproj\"", "\"test/Foo.Tests/Foo.Tests.csproj\""));
    }

    [Test]
    public async Task Init_writes_an_array_for_several_values()
    {
        TwoSuitesRepo();
        await Assert.That(InitCommand.Run(null, null, null, false, plain: true, cwd: _root)).IsEqualTo(1)
            .Because("without --yes or a terminal the suggestion is printed, not taken");

        await Assert.That(InitCommand.Run(["src/Foo/Foo.csproj", "src/Bar/Bar.csproj"], null, null, false, plain: true,
            cwd: _root, yes: true)).IsEqualTo(0);

        var (project, tests) = Written();
        await Assert.That(project).IsEqualTo("[\"src/Foo/Foo.csproj\",\"src/Bar/Bar.csproj\"]");
        await Assert.That(tests).IsEqualTo(
            "[\"test/Foo.Tests/Foo.Tests.csproj\",\"test/Foo.IntegrationTests/Foo.IntegrationTests.csproj\"]");
    }

    // --- The checklist ----------------------------------------------------------------------------

    private static MultiSelect Checklist(params int[] initially) => new(
        [new("Alpha", "", "a"), new("Beta", "", "b"), new("Nova", "", "n")], initially);

    [Test]
    public async Task Space_toggles_and_a_and_n_check_all_and_none()
    {
        var select = Checklist(0);

        select.Move(1);
        select.Char(' ');
        await Assert.That(select.Checked).IsEquivalentTo([0, 1]);
        select.Char('n');
        await Assert.That(select.Checked).IsEmpty();
        select.Char('a');
        await Assert.That(select.Checked).IsEquivalentTo([0, 1, 2]);
    }

    [Test]
    public async Task Typing_filters_and_slash_lets_a_filter_start_with_a_or_n()
    {
        var select = Checklist();

        select.Char('b');
        await Assert.That(select.View).IsEquivalentTo([1]);
        select.Char('a'); // inside a filter, a letter is the filter's
        await Assert.That(select.Filter).IsEqualTo("ba");
        await Assert.That(select.Checked).IsEmpty();
        select.Backspace();
        select.Backspace();
        await Assert.That(select.Filtering).IsFalse();

        select.Char('/');
        select.Char('n');
        await Assert.That(select.View).IsEquivalentTo([2]);
        select.Char(' ');
        await Assert.That(select.Checked).IsEquivalentTo([2]);
    }

    [Test]
    public async Task Enter_is_refused_with_nothing_checked()
    {
        var select = Checklist();

        await Assert.That(select.Accept()).IsFalse();
        await Assert.That(select.Problem).IsNotNull();
        select.Char(' ');
        await Assert.That(select.Problem).IsNull();
        await Assert.That(select.Accept()).IsTrue();
    }
}
