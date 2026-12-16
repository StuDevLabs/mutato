using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// `mutato init`'s output: the .mutato/ home with a config.json the loader can read
/// back, and the .gitignore upgrade from the bare-run self-hiding variant to the committable one.
/// Runs in-process with an explicit cwd (init never reads the ambient current directory).
/// </summary>
public class InitCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mutato-init-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private string Project(string relDir, string name)
    {
        var p = Path.Combine(_root, relDir, $"{name}.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        return p;
    }

    private int RunInit(
        InitCommand.StrykerMode stryker = InitCommand.StrykerMode.Ask,
        string? strykerPath = null) => InitCommand.Run(
        [Project("src/Foo", "Foo")], [Project("test/Foo.Tests", "Foo.Tests")],
        source: null, addHooks: false, plain: true, cwd: _root, stryker: stryker, strykerPath: strykerPath);

    // A real Stryker config's shape.
    private const string StrykerJson =
        """
        { "stryker-config": { "solution": "Foo.slnx", "project": "Foo.csproj",
          "thresholds": { "high": 95, "low": 85, "break": 80 },
          "since": { "target": "develop", "ignore-changes-in": ["**/*.md"] } } }
        """;

    [Test]
    public async Task Init_writes_a_config_json_the_loader_reads_back()
    {
        var exit = RunInit();

        await Assert.That(exit).IsEqualTo(0);
        var cfg = MutationConfig.Load(null, _root, out var loadedFrom);
        await Assert.That(loadedFrom).IsEqualTo(Path.Combine(_root, ".mutato", "config.json"));
        await Assert.That(cfg.Projects).IsEquivalentTo([Path.Combine(_root, "src", "Foo", "Foo.csproj")]);
        await Assert.That(cfg.TestProjects).IsEquivalentTo([
            Path.Combine(_root, "test", "Foo.Tests", "Foo.Tests.csproj")
        ]);

        // A list is an array even of one, so a second suite is a line added, not a shape changed.
        var written = await File.ReadAllTextAsync(Path.Combine(_root, ".mutato", "config.json"));
        await Assert.That(written).Contains("\"projects\": [");
        await Assert.That(written).Contains("\"test-projects\": [");

        var gitignore = await File.ReadAllTextAsync(Path.Combine(_root, ".mutato", ".gitignore"));
        await Assert.That(gitignore).IsEqualTo(MutatoDir.CommittableGitIgnore);
    }

    [Test]
    public async Task The_starter_links_the_schema_and_its_commented_settings_uncomment_cleanly()
    {
        RunInit();
        var cfgPath = Path.Combine(_root, ".mutato", "config.json");
        var starter = await File.ReadAllTextAsync(cfgPath);
        await Assert.That(starter).Contains($"\"$schema\": \"{MutationConfig.SchemaUrl}\"");

        // Uncomment every setting line at once — the worst case for comma placement — and
        // the file must still load, with every key known.
        var uncommented = string.Join('\n', starter.Split('\n').Select(l =>
            l.TrimStart().StartsWith("// \"", StringComparison.Ordinal) ? l.Replace("// \"", "\"") : l));
        await File.WriteAllTextAsync(cfgPath, uncommented);
        var diag = new StringWriter();
        var cfg = MutationConfig.Load(null, _root, out _, diag);

        await Assert.That(diag.ToString()).IsEmpty();
        await Assert.That(cfg.Workers).IsEqualTo(4);
        await Assert.That(cfg.Since).IsEqualTo("origin/main");
        await Assert.That(cfg.Thresholds?.Break).IsEqualTo(60);
    }

    [Test]
    public async Task Init_upgrades_the_self_hiding_gitignore_a_bare_run_left_behind()
    {
        // A bare `mutato` run created .mutato/ purely for its report — git never saw it.
        // Init makes the directory committable, but must not touch a user-edited file.
        Directory.CreateDirectory(Path.Combine(_root, ".mutato"));
        var gitignorePath = Path.Combine(_root, ".mutato", ".gitignore");
        File.WriteAllText(gitignorePath, MutatoDir.SelfHidingGitIgnore);

        RunInit();
        await Assert.That(await File.ReadAllTextAsync(gitignorePath)).IsEqualTo(MutatoDir.CommittableGitIgnore);

        File.WriteAllText(gitignorePath, "# mine\n/reports/\n/scratch/\n");
        RunInit();
        await Assert.That(await File.ReadAllTextAsync(gitignorePath)).IsEqualTo("# mine\n/reports/\n/scratch/\n");
    }

    [Test]
    public async Task Init_upgrades_a_self_hiding_gitignore_an_earlier_mutato_wrote()
    {
        // The literal a pre-JSON mutato wrote, typed out here rather than read from
        // MutatoDir: the point is that a repo still carrying it gets upgraded.
        Directory.CreateDirectory(Path.Combine(_root, ".mutato"));
        var gitignorePath = Path.Combine(_root, ".mutato", ".gitignore");
        File.WriteAllText(gitignorePath,
            """
            # Created by a mutato run for its report output. `mutato init` replaces this with
            # the committable shape (config.toml + a .gitignore that hides only reports/).
            *

            """);

        RunInit();

        await Assert.That(await File.ReadAllTextAsync(gitignorePath)).IsEqualTo(MutatoDir.CommittableGitIgnore);
    }

    [Test]
    public async Task Init_is_idempotent_over_its_own_config()
    {
        RunInit();
        var cfgPath = Path.Combine(_root, ".mutato", "config.json");
        File.WriteAllText(cfgPath, """{ "workers": 7 }""");

        var exit = RunInit();

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(await File.ReadAllTextAsync(cfgPath)).IsEqualTo("""{ "workers": 7 }""")
            .Because("an existing config must be skipped, not rewritten");
    }

    [Test]
    public async Task From_stryker_writes_thresholds_and_since_the_loader_reads_back()
    {
        File.WriteAllText(Path.Combine(_root, "stryker-config.json"), StrykerJson);

        var exit = RunInit(InitCommand.StrykerMode.Import);

        await Assert.That(exit).IsEqualTo(0);
        var diag = new StringWriter();
        var cfg = MutationConfig.Load(null, _root, out _, diag);
        await Assert.That(cfg.Thresholds?.High).IsEqualTo(95);
        await Assert.That(cfg.Thresholds?.Break).IsEqualTo(80);
        await Assert.That(cfg.Since).IsEqualTo("develop");
        await Assert
            .That(diag.ToString())
            .IsEmpty()
            .Because("thresholds.low must be dropped, not written as an unknown key");
        // The imported keys are real keys — not offered again in the commented block.
        var text = await File.ReadAllTextAsync(Path.Combine(_root, ".mutato", "config.json"));
        await Assert.That(text).DoesNotContain("// \"since\"");
        await Assert.That(text).DoesNotContain("// \"thresholds\"");
        await Assert.That(text).Contains("// \"workers\"");
    }

    [Test]
    public async Task From_stryker_writes_ignore_methods_the_loader_reads_back()
    {
        File.WriteAllText(Path.Combine(_root, "stryker-config.json"),
            """{ "stryker-config": { "ignore-methods": ["*Exception.ctor", "fennecs.*.Throw*"] } }""");

        await Assert.That(RunInit(InitCommand.StrykerMode.Import)).IsEqualTo(0);

        var diag = new StringWriter();
        var cfg = MutationConfig.Load(null, _root, out _, diag);
        await Assert.That(cfg.IgnoreMethods).IsEquivalentTo(["*Exception.ctor", "fennecs.*.Throw*"]);
        await Assert.That(diag.ToString()).IsEmpty();
    }

    /// <summary>A Stryker config's test-projects are the suites checked by default (ADR 0002), so --yes writes all
    /// of them, in the order runs sweep them; a --test-project given to init wins over them.</summary>
    [Test]
    public async Task From_stryker_writes_every_test_project_unless_init_was_given_one()
    {
        var foo = Project("src/Foo", "Foo");
        foreach (var suite in new[] { "Foo.Tests", "Foo.Integration.Tests" })
        {
            var p = Path.Combine(_root, "test", suite, $"{suite}.csproj");
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup>
                    <PackageReference Include="xunit" />
                    <ProjectReference Include="../../src/Foo/Foo.csproj" />
                  </ItemGroup>
                </Project>
                """);
        }
        File.WriteAllText(Path.Combine(_root, "stryker-config.json"),
            """
            { "stryker-config": { "test-projects": [
                "test/Foo.Integration.Tests/Foo.Integration.Tests.csproj", "test/Foo.Tests/Foo.Tests.csproj" ] } }
            """);

        var exit = InitCommand.Run([foo], null, source: null, addHooks: false, plain: true, cwd: _root,
            stryker: InitCommand.StrykerMode.Import, yes: true);

        await Assert.That(exit).IsEqualTo(0);
        var cfg = MutationConfig.Load(null, _root, out _);
        await Assert.That(string.Join(", ", cfg.TestProjects!)).IsEqualTo(
            Path.Combine(_root, "test", "Foo.Tests", "Foo.Tests.csproj") + ", "
            + Path.Combine(_root, "test", "Foo.Integration.Tests", "Foo.Integration.Tests.csproj"));

        File.Delete(Path.Combine(_root, ".mutato", "config.json"));
        await Assert.That(RunInit(InitCommand.StrykerMode.Import)).IsEqualTo(0);
        await Assert.That(MutationConfig.Load(null, _root, out _).TestProjects).IsEquivalentTo([
            Path.Combine(_root, "test", "Foo.Tests", "Foo.Tests.csproj")
        ]);
    }

    [Test]
    public async Task Without_a_terminal_or_a_flag_the_stryker_config_is_not_imported()
    {
        File.WriteAllText(Path.Combine(_root, "stryker-config.json"), StrykerJson);

        await Assert.That(RunInit()).IsEqualTo(0);

        var cfg = MutationConfig.Load(null, _root, out _);
        await Assert.That(cfg.Since).IsNull();
        await Assert.That(cfg.Thresholds).IsNull();
    }

    [Test]
    public async Task No_stryker_skips_it()
    {
        File.WriteAllText(Path.Combine(_root, "stryker-config.json"), StrykerJson);

        await Assert.That(RunInit(InitCommand.StrykerMode.Skip)).IsEqualTo(0);

        await Assert.That(MutationConfig.Load(null, _root, out _).Since).IsNull();
    }

    [Test]
    public async Task A_stryker_config_in_the_test_project_folder_is_found()
    {
        // Stryker's docs put the config in the test project's folder and run from there.
        Directory.CreateDirectory(Path.Combine(_root, "test", "Foo.Tests"));
        File.WriteAllText(Path.Combine(_root, "test", "Foo.Tests", "stryker-config.json"),
            """{ "stryker-config": { "concurrency": 3, "mutate": ["Retry/*.cs"] } }""");

        await Assert.That(RunInit(InitCommand.StrykerMode.Import)).IsEqualTo(0);

        var cfg = MutationConfig.Load(null, _root, out _);
        await Assert.That(cfg.Workers).IsEqualTo(3);
        await Assert.That(cfg.Files).IsEquivalentTo(["src/Foo/Retry/*.cs"]);
    }

    [Test]
    public async Task A_stryker_config_beside_the_solution_above_the_test_project_is_found()
    {
        // The config sits with the solution in src/, between init's root and
        // the test project's folder, and Stryker is run from src/.
        Directory.CreateDirectory(Path.Combine(_root, "test"));
        File.WriteAllText(Path.Combine(_root, "test", "stryker-config.json"),
            """{ "stryker-config": { "concurrency": 3 } }""");

        await Assert.That(RunInit(InitCommand.StrykerMode.Import)).IsEqualTo(0);

        await Assert.That(MutationConfig.Load(null, _root, out _).Workers).IsEqualTo(3);
    }

    [Test]
    public async Task An_explicit_stryker_path_must_exist_and_a_yaml_one_is_not_imported()
    {
        await Assert.That(RunInit(InitCommand.StrykerMode.Import, "nope.json")).IsEqualTo(1);
        await Assert.That(File.Exists(Path.Combine(_root, ".mutato", "config.json"))).IsFalse()
            .Because("a missing --from-stryker file fails before anything is written");

        File.WriteAllText(Path.Combine(_root, "custom.yaml"), "stryker-config:\n  concurrency: 3\n");
        await Assert.That(RunInit(InitCommand.StrykerMode.Import, "custom.yaml")).IsEqualTo(0);
        await Assert.That(MutationConfig.Load(null, _root, out _).Workers).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_existing_jsonc_config_is_kept_and_no_config_json_is_written(bool import)
    {
        var jsonc = Path.Combine(_root, ".mutato", "config.jsonc");
        Directory.CreateDirectory(Path.GetDirectoryName(jsonc)!);
        File.WriteAllText(jsonc, """{ "workers": 7 } // mine""");
        File.WriteAllText(Path.Combine(_root, "stryker-config.json"), StrykerJson);

        await Assert.That(RunInit(import ? InitCommand.StrykerMode.Import : InitCommand.StrykerMode.Ask)).IsEqualTo(0);

        await Assert.That(await File.ReadAllTextAsync(jsonc)).IsEqualTo("""{ "workers": 7 } // mine""");
        await Assert.That(File.Exists(Path.Combine(_root, ".mutato", "config.json"))).IsFalse()
            .Because("both names would make every later run refuse");
    }

    [Test]
    public async Task An_existing_config_is_not_rewritten_by_an_import()
    {
        RunInit();
        var cfgPath = Path.Combine(_root, ".mutato", "config.json");
        File.WriteAllText(cfgPath, """{ "workers": 7 }""");
        File.WriteAllText(Path.Combine(_root, "stryker-config.json"), StrykerJson);

        await Assert.That(RunInit(InitCommand.StrykerMode.Import)).IsEqualTo(0);

        await Assert.That(await File.ReadAllTextAsync(cfgPath)).IsEqualTo("""{ "workers": 7 }""");
    }

    [Test]
    public async Task The_stryker_project_narrows_an_ambiguous_pick()
    {
        // Two libraries, one name-blind test project referencing both: discovery can't choose.
        Project("src/Foo", "Foo");
        Project("src/Bar", "Bar");
        var tests = Path.Combine(_root, "test", "All.Tests", "All.Tests.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(tests)!);
        File.WriteAllText(tests,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../../src/Foo/Foo.csproj" />
                <ProjectReference Include="../../src/Bar/Bar.csproj" />
              </ItemGroup>
            </Project>
            """);
        await Assert.That(InitCommand.Run(null, null, null, false, plain: true, cwd: _root)).IsEqualTo(1)
            .Because("without a hint the pair is ambiguous");

        File.WriteAllText(
            Path.Combine(_root, "stryker-config.json"),
            """{ "stryker-config": { "project": "Bar.csproj" } }""");
        await Assert.That(InitCommand.Run(null, null, null, false, plain: true, cwd: _root)).IsEqualTo(0);

        var cfg = MutationConfig.Load(null, _root, out _);
        await Assert.That(cfg.Projects).IsEquivalentTo([Path.Combine(_root, "src", "Bar", "Bar.csproj")]);
        await Assert.That(cfg.TestProjects).IsEquivalentTo([tests]);
    }

    [Test]
    public async Task Yes_takes_the_suggested_suites_of_a_target_two_suites_test()
    {
        // Two suites, each named for Foo: both are checked by default, so there is a choice to make.
        var foo = Project("src/Foo", "Foo");
        var suites = new[] { "Foo.Tests", "Foo.IntegrationTests" }.Select(name =>
        {
            var p = Path.Combine(_root, "test", name, $"{name}.csproj");
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p,
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../../src/Foo/Foo.csproj" /></ItemGroup>
                </Project>
                """);
            return p;
        }).ToList();
        await Assert.That(InitCommand.Run(null, null, null, false, plain: true, cwd: _root)).IsEqualTo(1)
            .Because("without --yes the suggestion is printed, not taken");
        await Assert.That(File.Exists(Path.Combine(_root, ".mutato", "config.json"))).IsFalse();

        await Assert.That(InitCommand.Run(null, null, null, false, plain: true, cwd: _root, yes: true)).IsEqualTo(0);

        var cfg = MutationConfig.Load(null, _root, out _);
        await Assert.That(cfg.Projects).IsEquivalentTo([foo]);
        await Assert.That(string.Join(", ", cfg.TestProjects!)).IsEqualTo(string.Join(", ", suites));
    }
}
