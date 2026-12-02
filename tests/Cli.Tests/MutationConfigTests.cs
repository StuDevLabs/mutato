using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The config loader's #224 shape: `.mutato/config.json` with keys that share the CLI
/// flag names (plural for a list), every list an array, and the .mutato-aware path anchor (a committed config points at sources relative to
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
    public async Task Json_keys_share_the_flag_names()
    {
        Write(".mutato/config.json",
            """
            {
              "projects": ["src/Foo/Foo.csproj"],
              "test-projects": ["test/Foo.Tests/Foo.Tests.csproj"],
              "filter": "Foo.Bar",
              "files": ["Window*.cs", "**/Retry/*.cs"],
              "test-classes": ["Foo.Tests.BarTests"],
              "exclude-test-classes": ["*EndToEnd*", "SlowTests"],
              "since": "origin/main",
              "target-framework": "net10.0",
              "configuration": "Release",
              "workers": 4,
              "timeout": 12,
              "audit-percent": 25,
              "recheck": true,
              "operators": ["numeric-literals", "guard-removal"],
              "data-detail": true,
              "include-generated": true,
              "precompile": false,
              "optimize": false,
              "thresholds": { "high": 80, "break": 60 }
            }
            """);

        var diag = new StringWriter();
        var cfg = MutationConfig.Load(null, _root, out var loadedFrom, diag);

        await Assert.That(diag.ToString()).IsEmpty();
        await Assert.That(loadedFrom).IsEqualTo(Path.Combine(_root, ".mutato", "config.json"));
        await Assert.That(cfg.Projects).IsEquivalentTo([Path.Combine(_root, "src", "Foo", "Foo.csproj")]);
        await Assert.That(cfg.TestProjects).IsEquivalentTo([
            Path.Combine(_root, "test", "Foo.Tests", "Foo.Tests.csproj")
        ]);
        await Assert.That(cfg.Filter).IsEqualTo("Foo.Bar");
        await Assert.That(cfg.Files).IsEquivalentTo(["Window*.cs", "**/Retry/*.cs"]);
        await Assert.That(cfg.TestClasses).IsEquivalentTo(["Foo.Tests.BarTests"]);
        await Assert.That(cfg.ExcludeTestClasses).IsEquivalentTo(["*EndToEnd*", "SlowTests"]);
        await Assert.That(cfg.Since).IsEqualTo("origin/main");
        await Assert.That(cfg.TargetFramework).IsEqualTo("net10.0");
        await Assert.That(cfg.Configuration).IsEqualTo("Release");
        await Assert.That(cfg.Workers).IsEqualTo(4);
        await Assert.That(cfg.Timeout).IsEqualTo(12);
        await Assert.That(cfg.AuditPercent).IsEqualTo(25);
        await Assert.That(cfg.Recheck).IsTrue();
        await Assert.That(cfg.HasOperator(MutationConfig.NumericLiteralsOperator)).IsTrue();
        await Assert.That(cfg.HasOperator(GatedOperators.GuardRemoval)).IsTrue();
        await Assert.That(cfg.HasOperator(GatedOperators.CallRemoval)).IsFalse();
        await Assert.That(cfg.DataDetail).IsTrue();
        await Assert.That(cfg.IncludeGenerated).IsTrue();
        await Assert.That(cfg.Precompile).IsFalse();
        await Assert.That(cfg.Optimize).IsFalse();
        await Assert.That(cfg.Thresholds?.High).IsEqualTo(80);
        await Assert.That(cfg.Thresholds?.Break).IsEqualTo(60);
    }

    [Test]
    public async Task A_list_key_takes_only_an_array()
    {
        // No string shorthand for a list (pre-release, ADR 0002's amendment): one shape, so a second entry is a line,
        // not a rewrite. Load refuses one value with the key and the array to write instead (#768), rather than
        // System.Text.Json's "could not be converted to System.String[]"; Load exits, so UpgradeErrors is the seam.
        string[] listKeys =
        [
            .. ConfigJsonContext.Default.MutationConfig.Properties
                .Where(p => p.PropertyType == typeof(string[]))
                .Select(p => p.Name)
        ];
        await Assert.That(listKeys).Contains("projects");
        await Assert.That(listKeys).Contains("ignore-methods");

        foreach (var key in listKeys)
        {
            await Assert.That(MutationConfig.UpgradeErrors($$"""{ "{{key}}": "one" }"""))
                .IsEquivalentTo([$$"""'{{key}}' takes a list: ["one"]"""])
                .Because(key);
            await Assert.That(MutationConfig.UpgradeErrors($$"""{ "{{key}}": ["one"] }""")).IsEmpty().Because(key);
        }
        await Assert.That(MutationConfig.UpgradeErrors("""{ "files": 3 }""")).IsEquivalentTo([
            "'files' takes a list: [3]"
        ]);
    }

    [Test]
    public async Task A_config_init_wrote_before_the_renames_gets_every_fix_in_one_run()
    {
        // The shape `mutato init` wrote until Nov 29 (one value as a plain string, `tests-project`): the run names both
        // renames, and the array each value needs, at once (#768) instead of one problem per run.
        var errors = MutationConfig.UpgradeErrors(
            """
            {
              "$schema": "https://mutato.dev/schema/v1/config.json",
              "project": "src/Foo/Foo.csproj",
              "tests-project": "test/Foo.Tests/Foo.Tests.csproj",
              "tf": "net8.0",
              // JSONC, as the loader reads it
              "workers": 2,
            }
            """);

        await Assert.That(errors).IsEquivalentTo([
            """'project' was renamed to 'projects', which takes a list: ["src/Foo/Foo.csproj"]""",
            """'tests-project' was renamed to 'test-projects', which takes a list: ["test/Foo.Tests/Foo.Tests.csproj"]""",
            "'tf' was renamed to 'target-framework'"
        ]);
    }

    [Test]
    public async Task A_type_error_elsewhere_does_not_hide_the_upgrade_errors()
    {
        // `workers` as a string fails deserialization; the renames still come out first, in the same run.
        await Assert.That(MutationConfig.UpgradeErrors("""{ "test-project": ["t.csproj"], "workers": "4" }"""))
            .IsEquivalentTo(["'test-project' was renamed to 'test-projects'"]);
        await Assert.That(MutationConfig.UpgradeErrors("[]")).IsEmpty();
        await Assert.That(() => MutationConfig.UpgradeErrors("{ not json")).Throws<JsonException>();
    }

    [Test]
    public async Task An_unknown_operator_warns_but_does_not_fail()
    {
        Write(".mutato/config.json", """{ "operators": ["guard-removal", "guard-remval"] }""");

        var diag = new StringWriter();
        var cfg = MutationConfig.Load(null, _root, out _, diag);

        await Assert.That(cfg.HasOperator(GatedOperators.GuardRemoval)).IsTrue();
        await Assert.That(diag.ToString()).Contains("unknown operator 'guard-remval'");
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
              "projects": ["src/Foo/Foo.csproj"],
              "html-report": ".mutato/reports/my.html",
              "json-report": ".mutato/reports/my.json",
              "test-assembly": "bin/Foo.Tests.dll"
            }
            """);

        var cfg = MutationConfig.Load(null, _root, out _);

        await Assert.That(cfg.Projects).IsEquivalentTo([Path.Combine(_root, "src", "Foo", "Foo.csproj")]);
        await Assert.That(cfg.HtmlReport).IsEqualTo(Path.Combine(_root, ".mutato", "reports", "my.html"));
        await Assert.That(cfg.JsonReport).IsEqualTo(Path.Combine(_root, ".mutato", "reports", "my.json"));
        await Assert.That(cfg.TestAssembly).IsEqualTo(Path.Combine(_root, "bin", "Foo.Tests.dll"));
    }

    [Test]
    public async Task Only_the_mutato_dir_config_is_found()
    {
        // The pre-.mutato ./mutation-config.json went before the first release: nothing reads it.
        Write("mutation-config.json", """{ "workers": 2 }""");

        var cfg = MutationConfig.Load(null, _root, out var loadedFrom);

        await Assert.That(loadedFrom).IsNull();
        await Assert.That(cfg.Workers).IsNull();
    }

    [Test]
    public async Task An_explicit_config_resolves_against_its_own_folder()
    {
        var custom = Write("elsewhere/custom.json", """{ "test-projects": ["T.csproj"], "workers": 6 }""");

        var cfg = MutationConfig.Load(custom, _root, out _, new StringWriter());

        await Assert.That(cfg.Workers).IsEqualTo(6);
        await Assert.That(cfg.TestProjects).IsEquivalentTo([Path.Combine(_root, "elsewhere", "T.csproj")]);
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
              "testsProject": ["T.csproj"],
              "guard-removal": true,
              "thresholds": { "high": 80, "hgih": 1 },
            }
            """);

        var diag = new StringWriter();
        var cfg = MutationConfig.Load(null, _root, out _, diag);

        await Assert.That(cfg.Workers).IsEqualTo(4);
        await Assert.That(cfg.TestProjects).IsNull();
        await Assert.That(cfg.Thresholds?.High).IsEqualTo(80);
        await Assert.That(diag.ToString()).Contains("unknown key 'filtr'");
        await Assert.That(diag.ToString()).Contains("unknown key 'testsProject'");
        // A gated operator is a name in operators, not a key of its own.
        await Assert.That(diag.ToString()).Contains("unknown key 'guard-removal'");
        await Assert.That(diag.ToString()).Contains("unknown key 'thresholds.hgih'");
    }

    [Test]
    public async Task A_renamed_key_is_an_error_naming_its_new_name()
    {
        // Load exits on these, so the check is driven through UpgradeErrors as Load drives it. Warning and ignoring
        // `project` would let the run auto-discover a target other than the one the config names.
        var errors = MutationConfig.UpgradeErrors(
            """{ "project": ["a.csproj"], "tf": "net8.0", "workers": 2, "filtr": "x" }""");

        await Assert.That(errors).IsEquivalentTo([
            "'project' was renamed to 'projects'",
            "'tf' was renamed to 'target-framework'"
        ]);
    }

    [Test]
    public async Task Every_renamed_key_names_a_key_the_loader_reads()
    {
        string[] keys = [.. ConfigJsonContext.Default.MutationConfig.Properties.Select(p => p.Name)];

        foreach (var (old, renamed) in MutationConfig.RenamedKeys)
        {
            await Assert.That(keys).Contains(renamed).Because(old);
            await Assert.That(keys).DoesNotContain(old).Because(old);
        }
    }

    [Test]
    public async Task Operator_names_are_the_flag_names()
    {
        // operators takes numeric-literals and every gated operator, each by the name its flag has.
        await Assert.That(MutationConfig.OperatorNames).IsEquivalentTo([
            "numeric-literals", .. GatedOperators.All.Select(GatedOperators.Name)
        ]);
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
        // it to auto-detection), not a host the registry knows; an old spelling stays valid in a committed config.
        await Assert.That(hosts)
            .IsEquivalentTo(["auto", .. TestHostRegistry.KnownHosts, .. TestHostRegistry.HostAliases.Keys]);
        var operators = root.GetProperty("properties").GetProperty("operators").GetProperty("items")
            .GetProperty("enum").EnumerateArray().Select(e => e.GetString()!).ToArray();
        await Assert.That(operators).IsEquivalentTo(MutationConfig.OperatorNames);
    }

    [Test]
    public async Task No_config_anywhere_is_a_valid_empty_config()
    {
        var cfg = MutationConfig.Load(null, _root, out var loadedFrom);

        await Assert.That(loadedFrom).IsNull();
        await Assert.That(cfg.Projects).IsNull();
    }
}
