using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The config loader's #224 shape: `.mutato/config.json` with keys that mirror the CLI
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
    public async Task Json_keys_mirror_the_flag_names()
    {
        Write(".mutato/config.json",
            """
            {
              "project": "src/Foo/Foo.csproj",
              "tests-project": "test/Foo.Tests/Foo.Tests.csproj",
              "filter": "Foo.Bar",
              "test-class": "Foo.Tests.BarTests",
              "exclude-test-class": "*EndToEnd*,SlowTests",
              "since": "origin/main",
              "configuration": "Release",
              "workers": 4,
              "timeout": 12,
              "audit": 25,
              "recheck": true,
              "numeric-literals": true,
              "data-detail": true,
              "collection-literals": true,
              "pattern-constants": true,
              "force-conditionals": true,
              "option-defaults": true,
              "blank-predicates": true,
              "guard-removal": true,
              "assignment-removal": true,
              "call-removal": true,
              "linq-unwrap": true,
              "math-methods": true,
              "date-time-units": true,
              "numeric-unary": true,
              "for-increments": true,
              "include-generated": true,
              "shared-output": true,
              "precompile": false,
              "optimize": false,
              "thresholds": { "high": 80, "break": 60 }
            }
            """);

        var cfg = MutationConfig.Load(null, _root, out var loadedFrom);

        await Assert.That(loadedFrom).IsEqualTo(Path.Combine(_root, ".mutato", "config.json"));
        await Assert.That(cfg.Project).IsEquivalentTo([Path.Combine(_root, "src", "Foo", "Foo.csproj")]);
        await Assert.That(cfg.TestsProject).IsEquivalentTo([
            Path.Combine(_root, "test", "Foo.Tests", "Foo.Tests.csproj")
        ]);
        await Assert.That(cfg.Filter).IsEqualTo("Foo.Bar");
        await Assert.That(cfg.TestClass).IsEqualTo("Foo.Tests.BarTests");
        await Assert.That(cfg.ExcludeTestClass).IsEqualTo("*EndToEnd*,SlowTests");
        await Assert.That(cfg.Since).IsEqualTo("origin/main");
        await Assert.That(cfg.Configuration).IsEqualTo("Release");
        await Assert.That(cfg.Workers).IsEqualTo(4);
        await Assert.That(cfg.Timeout).IsEqualTo(12);
        await Assert.That(cfg.Audit).IsEqualTo(25);
        await Assert.That(cfg.Recheck).IsTrue();
        await Assert.That(cfg.NumericLiterals).IsTrue();
        await Assert.That(cfg.DataDetail).IsTrue();
        // The gated operators (#191). They mirror flag names like every other key, and the
        // point of listing all thirteen is that the CLI's thirteen booleans and the config's
        // thirteen keys are what fan back into ONE MUTATO_GATED entry — a key that silently never
        // reached the wrapper would look exactly like a row that found nothing to mutate.
        // Three are fsc-only rows; guard-removal (#357), assignment-removal (#361),
        // call-removal (#418), linq-unwrap (#415), math-methods (#419), date-time-units
        // (#420), numeric-unary (#417) and for-increments (#527) are the csc ones; force-conditionals and pattern-constants are
        // honoured by both.
        await Assert.That(cfg.CollectionLiterals).IsTrue();
        await Assert.That(cfg.PatternConstants).IsTrue();
        await Assert.That(cfg.ForceConditionals).IsTrue();
        await Assert.That(cfg.OptionDefaults).IsTrue();
        await Assert.That(cfg.BlankPredicates).IsTrue();
        await Assert.That(cfg.GuardRemoval).IsTrue();
        await Assert.That(cfg.AssignmentRemoval).IsTrue();
        await Assert.That(cfg.CallRemoval).IsTrue();
        await Assert.That(cfg.LinqUnwrap).IsTrue();
        await Assert.That(cfg.MathMethods).IsTrue();
        await Assert.That(cfg.DateTimeUnits).IsTrue();
        await Assert.That(cfg.NumericUnary).IsTrue();
        await Assert.That(cfg.ForIncrements).IsTrue();
        await Assert.That(cfg.IncludeGenerated).IsTrue();
        await Assert.That(cfg.SharedOutput).IsTrue();
        await Assert.That(cfg.Precompile).IsFalse();
        await Assert.That(cfg.Optimize).IsFalse();
        await Assert.That(cfg.Thresholds?.High).IsEqualTo(80);
        await Assert.That(cfg.Thresholds?.Break).IsEqualTo(60);
    }

    [Test]
    public async Task Relative_paths_in_a_mutato_dir_config_anchor_at_the_parent()
    {
        // The config lives in .mutato/ but `html = ".mutato/reports/…"` and
        // `project = "src/…"` both read naturally from the repo root — resolving
        // against the config's own directory would demand "../src/…" everywhere.
        Write(".mutato/config.json",
            """
            {
              "project": "src/Foo/Foo.csproj",
              "html": ".mutato/reports/my.html",
              "json": ".mutato/reports/my.json"
            }
            """);

        var cfg = MutationConfig.Load(null, _root, out _);

        await Assert.That(cfg.Project).IsEquivalentTo([Path.Combine(_root, "src", "Foo", "Foo.csproj")]);
        await Assert.That(cfg.Html).IsEqualTo(Path.Combine(_root, ".mutato", "reports", "my.html"));
        await Assert.That(cfg.Json).IsEqualTo(Path.Combine(_root, ".mutato", "reports", "my.json"));
    }

    [Test]
    public async Task Legacy_json_still_loads_silently_when_no_config_json_exists()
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
        await Assert.That(cfg.Project).IsEquivalentTo([Path.Combine(_root, "src", "Foo", "Foo.csproj")]);
        await Assert.That(cfg.Workers).IsEqualTo(2);
        await Assert
            .That(diag.ToString())
            .IsEmpty()
            .Because("silent migration: the legacy file must load without nagging");
    }

    [Test]
    public async Task Config_json_wins_over_a_legacy_json_sitting_beside_it()
    {
        Write(".mutato/config.json", """{ "workers": 8 }""");
        Write("mutation-config.json", """{ "workers": 2 }""");

        var cfg = MutationConfig.Load(null, _root, out var loadedFrom);

        await Assert.That(loadedFrom).IsEqualTo(Path.Combine(_root, ".mutato", "config.json"));
        await Assert.That(cfg.Workers).IsEqualTo(8);
    }

    [Test]
    public async Task An_explicit_config_reads_the_current_shape_unless_named_like_the_legacy_file()
    {
        var current = Write("elsewhere/custom.json", """{ "tests-project": "T.csproj", "workers": 6 }""");
        var legacy = Write("elsewhere/mutation-config.json", """{ "testsProject": "T.csproj", "workers": 3 }""");

        var fromCurrent = MutationConfig.Load(current, _root, out _, new StringWriter());
        var fromLegacy = MutationConfig.Load(legacy, _root, out _, new StringWriter());

        await Assert.That(fromCurrent.Workers).IsEqualTo(6);
        await Assert.That(fromCurrent.TestsProject).IsEquivalentTo([Path.Combine(_root, "elsewhere", "T.csproj")]);
        await Assert.That(fromLegacy.Workers).IsEqualTo(3);
        await Assert.That(fromLegacy.TestsProject).IsEquivalentTo([Path.Combine(_root, "elsewhere", "T.csproj")]);
    }

    [Test]
    public async Task Unknown_keys_warn_but_do_not_fail()
    {
        // Forward compatibility: a config written for a newer mutato (or a typo) must not
        // silently do nothing — but it must not brick the run either. Keys are
        // case-sensitive, so a camelCase key is a typo here too.
        Write(".mutato/config.json",
            """
            {
              // comments and trailing commas are tolerated
              "workers": 4,
              "filtr": "Oops",
              "testsProject": "T.csproj",
              "thresholds": { "high": 80, "hgih": 1 },
            }
            """);

        var diag = new StringWriter();
        var cfg = MutationConfig.Load(null, _root, out _, diag);

        await Assert.That(cfg.Workers).IsEqualTo(4);
        await Assert.That(cfg.TestsProject).IsNull();
        await Assert.That(cfg.Thresholds?.High).IsEqualTo(80);
        await Assert.That(diag.ToString()).Contains("unknown key 'filtr'");
        await Assert.That(diag.ToString()).Contains("unknown key 'testsProject'");
        await Assert.That(diag.ToString()).Contains("unknown key 'thresholds.hgih'");
    }

    [Test]
    public async Task Gated_operator_names_are_the_config_keys()
    {
        // The keys come from a kebab-case naming policy, not from GatedOperators — this pins
        // that the two spellings agree, row by row.
        var json = new MutationConfig
        {
            CollectionLiterals = true,
            PatternConstants = true,
            ForceConditionals = true,
            OptionDefaults = true,
            BlankPredicates = true,
            GuardRemoval = true,
            AssignmentRemoval = true,
            CallRemoval = true,
            LinqUnwrap = true,
            MathMethods = true,
            DateTimeUnits = true,
            NumericUnary = true,
            ForIncrements = true,
        }.ToJson();

        foreach (var op in GatedOperators.All)
        {
            await Assert.That(json).Contains($"\"{GatedOperators.Name(op)}\": true");
        }
    }

    [Test]
    public async Task The_schema_key_is_accepted_silently()
    {
        Write(".mutato/config.json", $$"""{ "$schema": "{{MutationConfig.SchemaUrl}}", "workers": 2 }""");

        var diag = new StringWriter();
        var cfg = MutationConfig.Load(null, _root, out _, diag);

        await Assert.That(cfg.Workers).IsEqualTo(2);
        await Assert.That(diag.ToString()).IsEmpty();
    }

    [Test]
    public async Task The_published_schema_lists_exactly_the_keys_the_loader_reads()
    {
        // web/public/schema/v1/config.json is hand-written: a key added to MutationConfig but
        // not to the schema shows as an error in every editor, and a schema key the loader
        // doesn't know completes into a warning. Both directions fail here.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Mutato.slnx")))
        {
            dir = dir.Parent;
        }
        using var schema = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(dir!.FullName, "web", "public", "schema", "v1", "config.json")));
        var root = schema.RootElement;

        static string[] Keys(JsonElement obj) =>
            [.. obj.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order()];

        static string[] Props(JsonTypeInfo info) =>
            [
                .. info
                    .Properties
                    .Where(p => p.PropertyType != typeof(Dictionary<string, JsonElement>))
                    .Select(p => p.Name)
                    .Order()
            ];

        await Assert.That(root.GetProperty("$id").GetString()).IsEqualTo(MutationConfig.SchemaUrl);
        await Assert.That(Keys(root)).IsEquivalentTo(Props(ConfigJsonContext.Default.MutationConfig));
        await Assert.That(Keys(root.GetProperty("properties").GetProperty("thresholds")))
            .IsEquivalentTo(Props(ConfigJsonContext.Default.ThresholdConfig));
        var hosts = root.GetProperty("properties").GetProperty("host").GetProperty("enum")
            .EnumerateArray().Select(e => e.GetString()!).ToArray();
        // "auto" is the config's explicit spelling of "unset" (Orchestrator.ResolvePlan maps
        // it to auto-detection), not a host the registry knows.
        await Assert.That(hosts).IsEquivalentTo(["auto", .. TestHostRegistry.KnownHosts]);
    }

    [Test]
    public async Task No_config_anywhere_is_a_valid_empty_config()
    {
        var cfg = MutationConfig.Load(null, _root, out var loadedFrom);

        await Assert.That(loadedFrom).IsNull();
        await Assert.That(cfg.Project).IsNull();
    }
}
