using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// `mutato init`'s #224 output: the .mutato/ home with a config.toml the loader can read
/// back, a legacy mutation-config.json migrated into it (values carried verbatim — they
/// were cwd-relative and config.toml resolves against the same directory), and the
/// .gitignore upgrade from the bare-run self-hiding variant to the committable one.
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

    private int RunInit() => InitCommand.Run(
        Project("src/Foo", "Foo"), Project("test/Foo.Tests", "Foo.Tests"),
        source: null, addHooks: false, plain: true, cwd: _root);

    [Test]
    public async Task Init_writes_a_config_toml_the_loader_reads_back()
    {
        var exit = RunInit();

        await Assert.That(exit).IsEqualTo(0);
        var cfg = MutationConfig.Load(null, _root, out var loadedFrom);
        await Assert.That(loadedFrom).IsEqualTo(Path.Combine(_root, ".mutato", "config.toml"));
        await Assert.That(cfg.Project).IsEqualTo(Path.Combine(_root, "src", "Foo", "Foo.csproj"));
        await Assert.That(cfg.TestsProject).IsEqualTo(Path.Combine(_root, "test", "Foo.Tests", "Foo.Tests.csproj"));

        var gitignore = await File.ReadAllTextAsync(Path.Combine(_root, ".mutato", ".gitignore"));
        await Assert.That(gitignore).IsEqualTo(MutatoDir.CommittableGitIgnore);
    }

    [Test]
    public async Task A_legacy_json_config_migrates_into_the_toml()
    {
        File.WriteAllText(Path.Combine(_root, "mutation-config.json"),
            """
            {
              "project":      "src/Foo/Foo.csproj",
              "testsProject": "test/Foo.Tests/Foo.Tests.csproj",
              "filter":       "Foo.Bar",
              "workers":      4,
              "recheck":      true,
              "configuration": "Release",
              "thresholds":   { "high": 80, "break": 60 }
            }
            """);

        var exit = RunInit();

        await Assert.That(exit).IsEqualTo(0);
        var cfg = MutationConfig.Load(null, _root, out var loadedFrom);
        await Assert.That(loadedFrom).IsEqualTo(Path.Combine(_root, ".mutato", "config.toml"));
        await Assert.That(cfg.Filter).IsEqualTo("Foo.Bar");
        await Assert.That(cfg.Workers).IsEqualTo(4);
        await Assert.That(cfg.Configuration).IsEqualTo("Release");
        await Assert.That(cfg.Recheck).IsEqualTo(true);
        await Assert.That(cfg.Thresholds?.High).IsEqualTo(80);
        await Assert.That(cfg.Thresholds?.Break).IsEqualTo(60);
        // The old file is left in place (the user deletes it when ready); the toml wins.
        await Assert.That(File.Exists(Path.Combine(_root, "mutation-config.json"))).IsTrue();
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
    public async Task Init_is_idempotent_over_its_own_config()
    {
        RunInit();
        var cfgPath = Path.Combine(_root, ".mutato", "config.toml");
        var first = await File.ReadAllTextAsync(cfgPath);
        File.AppendAllText(cfgPath, "workers = 7\n");

        var exit = RunInit();

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(await File.ReadAllTextAsync(cfgPath)).IsEqualTo(first + "workers = 7\n")
            .Because("an existing config must be skipped, not rewritten");
    }
}
