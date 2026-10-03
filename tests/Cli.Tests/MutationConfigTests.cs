using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The config loader's #224 shape: `.mutato/config.toml` with keys that mirror the CLI
/// flag names, the legacy `./mutation-config.json` still loading silently underneath it,
/// and the .mutato-aware path anchor (a committed config points at sources relative to
/// the REPO ROOT, not to siblings of itself inside .mutato/). Only happy paths run here —
/// the malformed-config arms call Environment.Exit, which would take the test host down.
/// </summary>
public class MutationConfigTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mutato-config-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private string Write(string relPath, string content)
    {
        var p = Path.Combine(_root, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        return p;
    }

    [Test]
    public async Task Toml_keys_mirror_the_flag_names()
    {
        Write(".mutato/config.toml",
            """
            project        = "src/Foo/Foo.csproj"
            tests-project  = "test/Foo.Tests/Foo.Tests.csproj"
            filter         = "Foo.Bar"
            test-class     = "Foo.Tests.BarTests"
            since          = "origin/main"
            workers        = 4
            timeout        = 12
            audit          = 25
            recheck        = true
            numeric-literals   = true
            data-detail        = true
            collection-literals = true
            pattern-constants   = true
            force-conditionals  = true
            option-defaults     = true
            blank-predicates    = true
            guard-removal       = true
            assignment-removal  = true
            string-methods      = true
            include-generated  = true
            shared-output      = true

            [thresholds]
            high  = 80
            break = 60
            """);

        var cfg = MutationConfig.Load(null, _root, out var loadedFrom);

        await Assert.That(loadedFrom).IsEqualTo(Path.Combine(_root, ".mutato", "config.toml"));
        await Assert.That(cfg.Project).IsEqualTo(Path.Combine(_root, "src", "Foo", "Foo.csproj"));
        await Assert.That(cfg.TestsProject).IsEqualTo(Path.Combine(_root, "test", "Foo.Tests", "Foo.Tests.csproj"));
        await Assert.That(cfg.Filter).IsEqualTo("Foo.Bar");
        await Assert.That(cfg.TestClass).IsEqualTo("Foo.Tests.BarTests");
        await Assert.That(cfg.Since).IsEqualTo("origin/main");
        await Assert.That(cfg.Workers).IsEqualTo(4);
        await Assert.That(cfg.Timeout).IsEqualTo(12);
        await Assert.That(cfg.Audit).IsEqualTo(25);
        await Assert.That(cfg.Recheck).IsEqualTo(true);
        await Assert.That(cfg.NumericLiterals).IsEqualTo(true);
        await Assert.That(cfg.DataDetail).IsEqualTo(true);
        // The gated operators (#191). They mirror flag names like every other key, and the
        // point of listing all eight is that the CLI's eight booleans and the config's eight
        // keys are what fan back into ONE MUTATO_GATED entry — a key that silently never
        // reached the wrapper would look exactly like a row that found nothing to mutate.
        // Five are fsc rows; guard-removal (#357), assignment-removal (#361) and
        // string-methods (#410) are the csc ones.
        await Assert.That(cfg.CollectionLiterals).IsEqualTo(true);
        await Assert.That(cfg.PatternConstants).IsEqualTo(true);
        await Assert.That(cfg.ForceConditionals).IsEqualTo(true);
        await Assert.That(cfg.OptionDefaults).IsEqualTo(true);
        await Assert.That(cfg.BlankPredicates).IsEqualTo(true);
        await Assert.That(cfg.GuardRemoval).IsEqualTo(true);
        await Assert.That(cfg.AssignmentRemoval).IsEqualTo(true);
        await Assert.That(cfg.StringMethods).IsEqualTo(true);
        await Assert.That(cfg.IncludeGenerated).IsEqualTo(true);
        await Assert.That(cfg.SharedOutput).IsEqualTo(true);
        await Assert.That(cfg.Thresholds?.High).IsEqualTo(80);
        await Assert.That(cfg.Thresholds?.Break).IsEqualTo(60);
    }

    [Test]
    public async Task Relative_paths_in_a_mutato_dir_config_anchor_at_the_parent()
    {
        // The config lives in .mutato/ but `html = ".mutato/reports/…"` and
        // `project = "src/…"` both read naturally from the repo root — resolving
        // against the config's own directory would demand "../src/…" everywhere.
        Write(".mutato/config.toml",
            """
            project = "src/Foo/Foo.csproj"
            html    = ".mutato/reports/my.html"
            json    = ".mutato/reports/my.json"
            """);

        var cfg = MutationConfig.Load(null, _root, out _);

        await Assert.That(cfg.Project).IsEqualTo(Path.Combine(_root, "src", "Foo", "Foo.csproj"));
        await Assert.That(cfg.Html).IsEqualTo(Path.Combine(_root, ".mutato", "reports", "my.html"));
        await Assert.That(cfg.Json).IsEqualTo(Path.Combine(_root, ".mutato", "reports", "my.json"));
    }

    [Test]
    public async Task Legacy_json_still_loads_silently_when_no_toml_exists()
    {
        Write("mutation-config.json",
            """
            {
              // the legacy shape: camelCase keys, comments allowed
              "project": "src/Foo/Foo.csproj",
              "testsProject": "test/Foo.Tests/Foo.Tests.csproj",
              "workers": 2,
            }
            """);

        var diag = new StringWriter();
        var cfg = MutationConfig.Load(null, _root, out var loadedFrom, diag);

        await Assert.That(loadedFrom).IsEqualTo(Path.Combine(_root, "mutation-config.json"));
        await Assert.That(cfg.Project).IsEqualTo(Path.Combine(_root, "src", "Foo", "Foo.csproj"));
        await Assert.That(cfg.Workers).IsEqualTo(2);
        await Assert.That(diag.ToString()).IsEmpty().Because("silent migration: the legacy file must load without nagging");
    }

    [Test]
    public async Task Toml_wins_over_a_legacy_json_sitting_beside_it()
    {
        Write(".mutato/config.toml", """workers = 8""");
        Write("mutation-config.json", """{ "workers": 2 }""");

        var cfg = MutationConfig.Load(null, _root, out var loadedFrom);

        await Assert.That(loadedFrom).IsEqualTo(Path.Combine(_root, ".mutato", "config.toml"));
        await Assert.That(cfg.Workers).IsEqualTo(8);
    }

    [Test]
    public async Task An_explicit_config_dispatches_on_extension()
    {
        var toml = Write("elsewhere/custom.toml", """workers = 6""");
        var json = Write("elsewhere/custom.json", """{ "workers": 3 }""");

        var fromToml = MutationConfig.Load(toml, _root, out _);
        var fromJson = MutationConfig.Load(json, _root, out _);

        await Assert.That(fromToml.Workers).IsEqualTo(6);
        await Assert.That(fromJson.Workers).IsEqualTo(3);
    }

    [Test]
    public async Task Unknown_toml_keys_warn_but_do_not_fail()
    {
        // Forward compatibility: a config written for a newer mutato (or a typo) must not
        // silently do nothing — but it must not brick the run either.
        Write(".mutato/config.toml",
            """
            workers = 4
            filtr   = "Oops"
            """);

        var diag = new StringWriter();
        var cfg = MutationConfig.Load(null, _root, out _, diag);

        await Assert.That(cfg.Workers).IsEqualTo(4);
        await Assert.That(diag.ToString()).Contains("unknown key 'filtr'");
    }

    [Test]
    public async Task No_config_anywhere_is_a_valid_empty_config()
    {
        var cfg = MutationConfig.Load(null, _root, out var loadedFrom);

        await Assert.That(loadedFrom).IsNull();
        await Assert.That(cfg.Project).IsNull();
    }
}
