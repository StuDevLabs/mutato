using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// `mutato init`'s Stryker.NET import, as the pure parse + map it is: what carries over into
/// `.mutato/config.json` and — just as important — that every other key comes back in
/// <see cref="StrykerImport.Mapping.NotImported"/>, so nothing a repo wrote down is lost silently.
/// </summary>
public class StrykerImportTests
{
    private static StrykerImport.Mapping Map(string json, string? projectDir = "src/Foo")
    {
        var options = StrykerImport.Parse(json, out var error);
        if (options is null)
        {
            throw new InvalidOperationException(error);
        }
        return StrykerImport.Map(options.Value, projectDir);
    }

    private static string[] DroppedKeys(StrykerImport.Mapping m) => [.. m.NotImported.Select(d => d.Key)];

    [Test]
    public async Task Non_number_thresholds_and_concurrency_are_dropped_not_thrown()
    {
        // JsonElement.TryGetInt32 throws on a string or null rather than returning false.
        var m = Map("""{ "stryker-config": { "thresholds": { "high": null, "break": "80" }, "concurrency": "4" } }""");

        await Assert.That(m.Config.Thresholds).IsNull();
        await Assert.That(m.Config.Workers).IsNull();
        await Assert.That(DroppedKeys(m)).IsEquivalentTo(["thresholds.high", "thresholds.break", "concurrency"]);
    }

    [Test]
    public async Task The_Html2Markdown_config_imports_high_break_and_the_since_target()
    {
        var m = Map(
            """
            { "stryker-config": { "solution": "Html2Markdown.slnx", "project": "Html2Markdown.csproj",
              "thresholds": { "high": 95, "low": 85, "break": 80 },
              "since": { "target": "develop", "ignore-changes-in": ["**/*.md","**/*.yml"] } } }
            """);

        await Assert.That(m.Config.Thresholds?.High).IsEqualTo(95);
        await Assert.That(m.Config.Thresholds?.Break).IsEqualTo(80);
        await Assert.That(m.Config.Since).IsEqualTo("develop");
        await Assert.That(m.ProjectName).IsEqualTo("Html2Markdown.csproj");
        await Assert.That(DroppedKeys(m)).IsEquivalentTo(["solution", "thresholds.low", "since.ignore-changes-in"]);
    }

    [Test]
    public async Task Since_is_on_when_its_object_is_present_and_targets_master_by_default()
    {
        // Stryker's file config: the since object's presence enables it (enabled: null → true).
        await Assert.That(Map("""{ "stryker-config": { "since": { } } }""").Config.Since).IsEqualTo("master");
        await Assert.That(Map("""{ "stryker-config": { "since": true } }""").Config.Since).IsEqualTo("master");

        var off = Map("""{ "stryker-config": { "since": { "enabled": false, "target": "develop" } } }""");
        await Assert.That(off.Config.Since).IsNull();
        await Assert.That(DroppedKeys(off)).Contains("since");
        await Assert.That(Map("""{ "stryker-config": { "since": false } }""").Config.Since).IsNull();
    }

    [Test]
    public async Task Concurrency_configuration_and_target_framework_map_and_lookalikes_do_not()
    {
        var m = Map(
            """
            { "stryker-config": {
                "concurrency": 6, "configuration": "Release", "target-framework": "net8.0",
                "additional-timeout": 5000, "mutation-level": "Complete", "reporters": ["html"],
                "ignore-mutations": ["linq"], "ignore-methods": ["*Log"], "dashboard-url": "https://x",
                "some-future-key": 1 } }
            """);

        await Assert.That(m.Config.Workers).IsEqualTo(6);
        await Assert.That(m.Config.Configuration).IsEqualTo("Release");
        await Assert.That(m.Config.TargetFramework).IsEqualTo("net8.0");
        await Assert.That(m.Config.IgnoreMethods).IsEquivalentTo(["*Log"]);
        await Assert.That(m.Config.ExcludeOperators).IsEquivalentTo(["linq", "linq-unwrap"]);
        // additional-timeout is slack on top of the measured time — NOT mutato's ceiling.
        await Assert.That(m.Config.Timeout).IsNull();
        await Assert.That(DroppedKeys(m)).IsEquivalentTo(
            [
                "additional-timeout",
                "mutation-level",
                "reporters",
                "dashboard-url",
                "some-future-key"
            ]);
    }

    [Test]
    public async Task Ignore_methods_carry_over_verbatim_and_an_empty_list_is_no_setting()
    {
        // The globs mean the same in mutato.
        var m = Map(
            """
            { "stryker-config": { "ignore-methods": [
                "*Debug.Assert", "*Exception.ctor", "ThrowWildcard", "fennecs.*.Throw*", "", 3 ] } }
            """);

        await Assert.That(m.Config.IgnoreMethods)
            .IsEquivalentTo(["*Debug.Assert", "*Exception.ctor", "ThrowWildcard", "fennecs.*.Throw*"]);
        await Assert.That(m.Imported.Any(i => i.StartsWith("ignore-methods ", StringComparison.Ordinal))).IsTrue();
        await Assert.That(DroppedKeys(m)).IsEmpty();

        var empty = Map("""{ "stryker-config": { "ignore-methods": [] } }""");
        await Assert.That(empty.Config.IgnoreMethods).IsNull();
        await Assert.That(empty.Imported).IsEmpty();
        await Assert.That(DroppedKeys(Map("""{ "stryker-config": { "ignore-methods": "*Log" } }""")))
            .IsEquivalentTo(["ignore-methods"]);
    }

    [Test]
    public async Task Ignore_mutations_become_the_operators_each_mutator_names()
    {
        var m = Map(
            """
            { "stryker-config": { "ignore-mutations": [
                "Statement", "string", "Equality", "regex", "linq.Sum", "frobnicate", "", 3 ] } }
            """);

        await Assert.That(m.Config.ExcludeOperators).IsEquivalentTo([
            "block-removal", "call-removal", "assignment-removal", "guard-removal", "string", "equality", "comparison",
        ]);
        await Assert.That(m.Imported.Any(i => i.StartsWith("exclude-operators ", StringComparison.Ordinal))).IsTrue();
        // A mutator mutato has no counterpart to, a finer entry, an unknown name and an operator the config's
        // Logical still makes mutants of are each named, not lost.
        await Assert.That(DroppedKeys(m)).IsEquivalentTo([
            "ignore-mutations (Equality)", "ignore-mutations (regex)", "ignore-mutations (linq.Sum)",
            "ignore-mutations (frobnicate)",
        ]);
        await Assert.That(Map("""{ "stryker-config": { "ignore-mutations": [] } }""").Config.ExcludeOperators)
            .IsNull();
    }

    [Test]
    public async Task An_operator_Stryker_shares_between_mutators_is_excluded_once_all_of_them_are_ignored()
    {
        // Boolean's negated `if` and `while` conditions are forced conditions in mutato, as are Conditional's ternaries.
        var boolean = Map("""{ "stryker-config": { "ignore-mutations": ["boolean"] } }""");
        await Assert.That(boolean.Config.ExcludeOperators).IsEquivalentTo(["boolean"]);
        await Assert.That(boolean.NotImported.Select(d => (d.Key, d.Why))).IsEquivalentTo([
            ("ignore-mutations (boolean)",
                "`forced-conditional` not excluded: some of its mutants are Stryker's Conditional, which the config "
                + "keeps; add `forced-conditional` to exclude-operators to drop them all, or use a "
                + "`// Stryker disable boolean` comment where it matters"),
        ]);

        var both = Map(
            """{ "stryker-config": { "ignore-mutations": ["Boolean", "conditional", "equality", "logical"] } }""");
        await Assert.That(both.Config.ExcludeOperators).IsEquivalentTo([
            "boolean", "forced-conditional", "equality", "comparison", "pattern", "logical",
        ]);
        await Assert.That(both.NotImported).IsEmpty();

        // `??` is NullCoalescing's and `??=` Assignment's; mutato's null-handling makes both.
        var coalesce = Map("""{ "stryker-config": { "ignore-mutations": ["NullCoalescing"] } }""");
        await Assert.That(coalesce.Config.ExcludeOperators).IsNull();
        await Assert.That(DroppedKeys(coalesce)).IsEquivalentTo(["ignore-mutations (NullCoalescing)"]);
        await Assert.That(coalesce.NotImported.Single().Why).Contains("Stryker's Assignment");
        await Assert.That(Map("""{ "stryker-config": { "ignore-mutations": ["NullCoalescing", "Assignment"] } }""")
            .Config.ExcludeOperators).IsEquivalentTo(["null-handling", "assignment"]);
    }

    [Test]
    [Arguments("Debug|AnyCPU", "Debug", false)] // fennecs: solution-config syntax, which a project build rejects
    [Arguments("Release|Any CPU", "Release", false)]
    [Arguments("Release|x64", "Release", true)] // a real platform has no mutato flag: named, not lost
    public async Task A_configuration_platform_suffix_is_split_off(string value, string expected, bool platformDropped)
    {
        var m = Map($$"""{ "stryker-config": { "configuration": "{{value}}" } }""");

        await Assert.That(m.Config.Configuration).IsEqualTo(expected);
        await Assert.That(DroppedKeys(m).Contains("configuration (platform)")).IsEqualTo(platformDropped);
    }

    [Test]
    public async Task Mutate_globs_map_rooted_at_the_project_and_exclusions_map_to_exclude_files()
    {
        var m = Map("""
            { "stryker-config": { "mutate": ["**/*Service.cs", "Retry/*.cs", "!**/*.Generated.cs", "!Db/*.cs"] } }
            """);

        // A leading **/ is already a suffix match; a project-relative path is pinned by rooting it.
        await Assert.That(m.Config.Files).IsEquivalentTo(["**/*Service.cs", "src/Foo/Retry/*.cs"]);
        await Assert.That(m.Config.ExcludeFiles).IsEquivalentTo(["**/*.Generated.cs", "src/Foo/Db/*.cs"]);
        await Assert.That(DroppedKeys(m)).IsEmpty();
    }

    [Test]
    public async Task An_unmappable_exclusion_is_dropped_on_its_own()
    {
        // Leaving one exclusion out mutates more than Stryker did, never less, so the includes still map.
        var m = Map("""{ "stryker-config": { "mutate": ["Retry/*.cs", "!Gen/{A,B}.cs", "!**/*.Designer.cs"] } }""");

        await Assert.That(m.Config.Files).IsEquivalentTo(["src/Foo/Retry/*.cs"]);
        await Assert.That(m.Config.ExcludeFiles).IsEquivalentTo(["**/*.Designer.cs"]);
        await Assert.That(DroppedKeys(m)).IsEquivalentTo(["mutate \"!Gen/{A,B}.cs\""]);
    }

    [Test]
    public async Task Match_everything_mutate_writes_no_files_key()
    {
        await Assert.That(Map("""{ "stryker-config": { "mutate": ["**/*"] } }""").Config.Files).IsNull();
        // Only exclusions: Stryker includes everything else.
        var m = Map("""{ "stryker-config": { "mutate": ["!**/Migrations/*.cs"] } }""");
        await Assert.That(m.Config.Files).IsNull();
        await Assert.That(m.Config.ExcludeFiles).IsEquivalentTo(["**/Migrations/*.cs"]);
        await Assert.That(m.NotImported).IsEmpty();
    }

    [Test]
    [Arguments("*.*")]
    [Arguments("*")]
    public async Task A_bare_star_keeps_its_project_root_scope(string glob)
    {
        // `*` never crosses a directory in Stryker, so these mean the project's root files only —
        // writing no files key would add src/Foo/Nested/Bar.cs to every later run.
        var m = Map($$"""{ "stryker-config": { "mutate": ["{{glob}}"] } }""");
        await Assert.That(m.Config.Files).IsEquivalentTo([$"src/Foo/{glob}"]);
    }

    [Test]
    public async Task A_project_outside_the_init_root_is_anchored_without_parent_hops()
    {
        // init run from test/Foo.Tests: a ".." segment never appears in the absolute paths the
        // wrapper matches, so "../../src/Foo/Retry/*.cs" would match nothing.
        await Assert.That(Map("""{ "stryker-config": { "mutate": ["Retry/*.cs"] } }""", "../../src/Foo").Config.Files)
            .IsEquivalentTo(["src/Foo/Retry/*.cs"]);

        var ancestor = Map("""{ "stryker-config": { "mutate": ["Retry/*.cs"] } }""", "../..");
        await Assert.That(ancestor.Config.Files).IsNull();
        await Assert.That(DroppedKeys(ancestor)).IsEquivalentTo(["mutate \"Retry/*.cs\""]);
    }

    /// <summary>Several targets: the globs are relative to one project's folder and files would scope every
    /// target alike, so they aren't mapped at all; "everything" needs no folder and says nothing.</summary>
    [Test]
    public async Task Without_one_project_to_anchor_on_the_mutate_globs_are_not_mapped()
    {
        var m = Map("""{ "stryker-config": { "mutate": ["**/*Service.cs", "Retry/*.cs"] } }""", null);
        await Assert.That(m.Config.Files).IsNull();
        await Assert.That(DroppedKeys(m)).IsEquivalentTo(["mutate"]);

        // An exclusion that names no folder means the same in every target; one rooted at the project's folder doesn't.
        var everything = Map("""
            { "stryker-config": { "mutate": ["**/*", "!**/Migrations/*.cs", "!Db/*.cs"] } }
            """, null);
        await Assert.That(everything.Config.Files).IsNull();
        await Assert.That(everything.Config.ExcludeFiles).IsEquivalentTo(["**/Migrations/*.cs"]);
        await Assert.That(DroppedKeys(everything)).IsEquivalentTo(["mutate \"!Db/*.cs\""]);

        // The includes are dropped, but the exclusions beside them still map.
        var narrowed = Map("""
            { "stryker-config": { "mutate": ["**/*Service.cs", "!**/Gen.cs", "!Db/*.cs"] } }
            """, null);
        await Assert.That(narrowed.Config.Files).IsNull();
        await Assert.That(narrowed.Config.ExcludeFiles).IsEquivalentTo(["**/Gen.cs"]);
        await Assert.That(DroppedKeys(narrowed)).IsEquivalentTo(["mutate", "mutate \"!Db/*.cs\""]);
    }

    [Test]
    public async Task One_unmappable_include_keeps_the_whole_include_list_out()
    {
        // Importing only "Retry/*.cs" would mutate less than Stryker did — so nothing is written,
        // and both includes are listed.
        var m = Map("""{ "stryker-config": { "mutate": ["Retry/*.cs", "Core/Policy.cs{10..40}"] } }""");

        await Assert.That(m.Config.Files).IsNull();
        await Assert.That(DroppedKeys(m)).IsEquivalentTo([
            "mutate \"Core/Policy.cs{10..40}\"",
            "mutate \"Retry/*.cs\""
        ]);
    }

    [Test]
    public async Task A_double_star_inside_the_path_is_not_mapped()
    {
        // Stryker's Retry/**/*.cs includes Retry/X.cs; mutato's **/ needs a directory there.
        var m = Map("""{ "stryker-config": { "mutate": ["Retry/**/*.cs"] } }""");
        await Assert.That(m.Config.Files).IsNull();
        await Assert.That(DroppedKeys(m)).IsEquivalentTo(["mutate \"Retry/**/*.cs\""]);
    }

    [Test]
    public async Task Parse_tolerates_comments_and_rejects_a_file_without_the_root_object()
    {
        await Assert.That(
            StrykerImport.Parse("""{ /* c */ "stryker-config": { "concurrency": 2 } }""", out _)).IsNotNull();
        await Assert.That(StrykerImport.Parse("""{ "concurrency": 2 }""", out var e1)).IsNull();
        await Assert.That(e1).Contains("stryker-config");
        await Assert.That(StrykerImport.Parse("{ nope", out var e2)).IsNull();
        await Assert.That(e2).IsNotNull();
    }

    /// <summary>Stryker's test-projects is imported whole as test-projects (ADR 0002), in its order, each path rebased
    /// from the Stryker config's folder to the init root.</summary>
    [Test]
    public async Task Test_projects_import_whole_rebased_to_the_init_root()
    {
        var options = StrykerImport.Parse(
            """
            { "stryker-config": { "test-projects": [
                "../test/Foo.Tests/Foo.Tests.csproj", "..\\test\\Foo.Integration.Tests\\Foo.Integration.Tests.csproj",
                "./Local.Tests/Local.Tests.csproj" ] } }
            """, out _)!.Value;

        var m = StrykerImport.Map(options, "src/Foo", configDir: "src");

        await Assert.That(string.Join(", ", m.Config.TestProjects!)).IsEqualTo(
            "test/Foo.Tests/Foo.Tests.csproj, test/Foo.Integration.Tests/Foo.Integration.Tests.csproj, "
            + "src/Local.Tests/Local.Tests.csproj");
        await Assert.That(
            m.Imported.Any(i => i.StartsWith("test-projects test/Foo.Tests/Foo.Tests.csproj, "))).IsTrue();
        await Assert.That(DroppedKeys(m)).DoesNotContain("test-projects");
        // As written, for init's check against its pair.
        await Assert.That(m.TestProjects[0]).IsEqualTo("../test/Foo.Tests/Foo.Tests.csproj");
        // At the root, as given; an empty list imports nothing.
        await Assert.That(StrykerImport.Rooted("", "test/A.Tests.csproj")).IsEqualTo("test/A.Tests.csproj");
        await Assert.That(StrykerImport.Rooted("", "../A.Tests.csproj")).IsEqualTo("../A.Tests.csproj");
        // A config on a share or another drive, which a relative path from the init root can't reach, stays rooted there.
        await Assert.That(StrykerImport.Rooted("//server/share/config", "Tests/Tests.csproj"))
            .IsEqualTo("//server/share/config/Tests/Tests.csproj");
        // A UNC root is its server and share: a parent segment stops there.
        await Assert.That(StrykerImport.Rooted("//server/share/config", "../../Tests/Tests.csproj"))
            .IsEqualTo("//server/share/Tests/Tests.csproj");
        // The share itself, with or without its trailing slash.
        await Assert.That(StrykerImport.Rooted("//server/share", "Tests/Tests.csproj"))
            .IsEqualTo("//server/share/Tests/Tests.csproj");
        await Assert.That(StrykerImport.Rooted("//server/share/", "../Tests/Tests.csproj"))
            .IsEqualTo("//server/share/Tests/Tests.csproj");
        await Assert.That(StrykerImport.Rooted(@"D:\repo\config", @"..\Tests\Tests.csproj"))
            .IsEqualTo("D:/repo/Tests/Tests.csproj");
        await Assert.That(StrykerImport.Rooted("/elsewhere", "../../T.csproj")).IsEqualTo("/T.csproj");
        await Assert.That(Map("""{ "stryker-config": { "test-projects": [] } }""").Config.TestProjects).IsNull();
    }

    [Test]
    public async Task Agrees_checks_the_project_name_and_test_project_paths()
    {
        var root = Path.GetTempPath();
        var pair = new ProjectDiscovery.Pair(
            Path.Combine(root, "src", "Foo", "Foo.csproj"),
            Path.Combine(root, "test", "Foo.Tests", "Foo.Tests.csproj"));

        await Assert.That(StrykerImport.Agrees(Map("""{ "stryker-config": { } }"""), root, pair)).IsNull();
        await Assert.That(
            StrykerImport.Agrees(Map("""{ "stryker-config": { "project": "Foo.csproj" } }"""), root, pair)).IsTrue();
        await Assert.That(
            StrykerImport.Agrees(Map("""{ "stryker-config": { "project": "Bar.csproj" } }"""), root, pair)).IsFalse();
        await Assert.That(StrykerImport.Agrees(
            Map("""{ "stryker-config": { "test-projects": ["test/Foo.Tests/Foo.Tests.csproj"] } }"""), root, pair)).IsTrue();
    }

    [Test]
    public async Task Find_follows_Strykers_name_precedence()
    {
        var dir = Directory.CreateTempSubdirectory("mutato-stryker-").FullName;
        try
        {
            await Assert.That(StrykerImport.Find(dir)).IsNull();
            File.WriteAllText(Path.Combine(dir, "stryker-config.yaml"), "");
            File.WriteAllText(Path.Combine(dir, "stryker-config.yml"), "");
            await Assert.That(StrykerImport.Find(dir)).IsEqualTo(Path.Combine(dir, "stryker-config.yml"));
            File.WriteAllText(Path.Combine(dir, "stryker-config.json"), "{}");
            await Assert.That(StrykerImport.Find(dir)).IsEqualTo(Path.Combine(dir, "stryker-config.json"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task FindAbove_reads_a_test_folder_outside_the_root_but_never_walks_above_it()
    {
        // init run from lib/ with a sibling --test-project: the tests folder is outside the root.
        var dir = Directory.CreateTempSubdirectory("mutato-stryker-").FullName;
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(dir, "lib")).FullName;
            var tests = Directory.CreateDirectory(Path.Combine(dir, "tests", "Foo.Tests")).FullName;
            File.WriteAllText(Path.Combine(dir, "stryker-config.json"), "{}");
            await Assert.That(StrykerImport.FindAbove(tests, root)).IsNull();
            File.WriteAllText(Path.Combine(tests, "stryker-config.json"), "{}");
            await Assert.That(StrykerImport.FindAbove(tests, root)).IsEqualTo(
                Path.Combine(tests, "stryker-config.json"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
