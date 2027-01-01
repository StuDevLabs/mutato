using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The config loader's shape: `.mutato/config.json` (or `config.jsonc`) with keys that share the CLI
/// flag names (plural for a list), every list an array, and the .mutato-aware path anchor (a committed config points at sources relative to
/// the REPO ROOT, not to siblings of itself inside .mutato/), and `extends`.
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
              "exclude-files": ["**/*DbGen.fs"],
              "test-classes": ["Foo.Tests.BarTests"],
              "exclude-test-classes": ["*EndToEnd*", "SlowTests"],
              "since": "origin/main",
              "target-framework": "net10.0",
              "configuration": "Release",
              "msbuild-properties": { "EnableSourceLink": "true", "EmbedUntrackedSources": null },
              "workers": 4,
              "timeout": 12,
              "audit-percent": 25,
              "recheck": true,
              "operators": ["numeric-literals", "guard-removal"],
              "exclude-operators": ["block-removal", "String"],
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
        await Assert.That(cfg.ExcludeFiles).IsEquivalentTo(["**/*DbGen.fs"]);
        await Assert.That(cfg.TestClasses).IsEquivalentTo(["Foo.Tests.BarTests"]);
        await Assert.That(cfg.ExcludeTestClasses).IsEquivalentTo(["*EndToEnd*", "SlowTests"]);
        await Assert.That(cfg.Since).IsEqualTo("origin/main");
        await Assert.That(cfg.TargetFramework).IsEqualTo("net10.0");
        await Assert.That(cfg.Configuration).IsEqualTo("Release");
        await Assert.That(cfg.MsbuildProperties).IsNotNull();
        await Assert.That(cfg.MsbuildProperties!["EnableSourceLink"]).IsEqualTo("true");
        await Assert.That(cfg.MsbuildProperties["EmbedUntrackedSources"]).IsNull();
        await Assert.That(cfg.Workers).IsEqualTo(4);
        await Assert.That(cfg.Timeout).IsEqualTo(12);
        await Assert.That(cfg.AuditPercent).IsEqualTo(25);
        await Assert.That(cfg.Recheck).IsTrue();
        await Assert.That(cfg.HasOperator(MutationConfig.NumericLiteralsOperator)).IsTrue();
        await Assert.That(cfg.HasOperator(GatedOperators.GuardRemoval)).IsTrue();
        await Assert.That(cfg.HasOperator(GatedOperators.CallRemoval)).IsFalse();
        await Assert.That(cfg.ExcludeOperators).IsEquivalentTo(["block-removal", "String"]);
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
        // not a rewrite. Each arm here is a JsonException, which Load turns into an exit; the deserializer is the seam.
        foreach (var key in new[]
        {
            "projects",
            "test-projects",
            "files",
            "exclude-files",
            "test-classes",
            "exclude-test-classes",
            "exclude-tests",
            "exclude-test-categories",
            "operators",
            "exclude-operators"
        })
        {
            await Assert
                .That(() => JsonSerializer.Deserialize($$"""{ "{{key}}": "one" }""",
                    ConfigJsonContext.Default.MutationConfig))
                .Throws<JsonException>()
                .Because(key);
        }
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
    public async Task An_unknown_excluded_operator_warns_and_the_rest_reach_the_wrapper()
    {
        Write(".mutato/config.json", """{ "exclude-operators": ["block-removal", "Statement", null, "string"] }""");

        var diag = new StringWriter();
        var cfg = MutationConfig.Load(null, _root, out _, diag);

        await Assert.That(diag.ToString()).Contains("exclude-operators: unknown operator 'Statement'");
        await Assert.That(diag.ToString()).Contains("exclude-operators: unknown operator ''");
        await Assert.That(cfg.ExcludedCategories())
            .IsEquivalentTo(["BlockRemoval", "String"]);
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
              "sarif-report": ".mutato/reports/my.sarif",
              "test-assembly": "bin/Foo.Tests.dll"
            }
            """);

        var cfg = MutationConfig.Load(null, _root, out _);

        await Assert.That(cfg.Projects).IsEquivalentTo([Path.Combine(_root, "src", "Foo", "Foo.csproj")]);
        await Assert.That(cfg.HtmlReport).IsEqualTo(Path.Combine(_root, ".mutato", "reports", "my.html"));
        await Assert.That(cfg.JsonReport).IsEqualTo(Path.Combine(_root, ".mutato", "reports", "my.json"));
        await Assert.That(cfg.SarifReport).IsEqualTo(Path.Combine(_root, ".mutato", "reports", "my.sarif"));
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
        // Load exits on these, so the check is driven through the deserializer as Load drives it. Warning and ignoring
        // `project` would let the run auto-discover a target other than the one the config names.
        var cfg = JsonSerializer.Deserialize(
            """{ "project": ["a.csproj"], "tf": "net8.0", "workers": 2, "filtr": "x" }""",
            ConfigJsonContext.Default.MutationConfig)!;

        await Assert.That(cfg.RenamedKeyErrors()).IsEquivalentTo([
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
        var excludable = root.GetProperty("properties").GetProperty("exclude-operators").GetProperty("items")
            .GetProperty("enum").EnumerateArray().Select(e => e.GetString()!).ToArray();
        // Both spellings the docs give: kebab case and the report's own.
        await Assert.That(excludable)
            .IsEquivalentTo([
                .. MutationOperators.Categories.Select(MutationOperators.Name),
                .. MutationOperators.Categories
            ]);
    }

    [Test]
    public async Task A_jsonc_config_is_read_like_config_json()
    {
        Write(".mutato/config.jsonc",
            """
            {
              // GitHub renders these comments in a .jsonc file.
              "projects": ["src/Foo/Foo.csproj"],
              "workers": 3, /* inline */
            }
            """);

        var diag = new StringWriter();
        var cfg = MutationConfig.Load(null, _root, out var loadedFrom, diag);

        await Assert.That(diag.ToString()).IsEmpty();
        await Assert.That(loadedFrom).IsEqualTo(Path.Combine(_root, ".mutato", "config.jsonc"));
        await Assert.That(cfg.Projects).IsEquivalentTo([Path.Combine(_root, "src", "Foo", "Foo.csproj")]);
        await Assert.That(cfg.Workers).IsEqualTo(3);
    }

    [Test]
    public async Task Both_config_names_are_refused()
    {
        Write(".mutato/config.json", """{ "workers": 2 }""");
        Write(".mutato/config.jsonc", """{ "workers": 3 }""");

        await Assert.That(() => MutationConfig.Load(null, _root, out _, new StringWriter()))
            .Throws<ExitException>()
            .WithMessageContaining("both .mutato/config.json and .mutato/config.jsonc exist");
    }

    [Test]
    public async Task An_explicit_jsonc_config_anchors_at_the_repo_root_from_inside_mutato()
    {
        var path = Write(".mutato/config.testing.jsonc",
            """
            // A second config beside the default one.
            { "projects": ["src/Foo/Foo.csproj"] }
            """);

        var cfg = MutationConfig.Load(path, _root, out var loadedFrom, new StringWriter());

        await Assert.That(loadedFrom).IsEqualTo(path);
        await Assert.That(cfg.Projects).IsEquivalentTo([Path.Combine(_root, "src", "Foo", "Foo.csproj")]);
    }

    [Test]
    public async Task Extends_inherits_what_the_child_leaves_unset()
    {
        Write(".mutato/config.json",
            """
            {
              "thresholds": { "high": 100, "break": 60 },
              "msbuild-properties": { "EnableSourceLink": "true", "MyFlag": "from-parent" },
              "ignore-methods": ["*Exception.ctor", "Dispose"],
              "exclude-operators": ["block-removal", "call-removal"],
              "operators": ["guard-removal"],
              "workers": 4
            }
            """);
        var child = Write(".mutato/config.testing.json",
            """
            {
              "extends": "config.json",
              "exclude-operators": [],
              "operators": ["numeric-literals"],
              "thresholds": { "break": 90 },
              "msbuild-properties": { "enablesourcelink": null, "Extra": "from-child" }
            }
            """);

        var diag = new StringWriter();
        var cfg = MutationConfig.Load(child, _root, out var loadedFrom, diag);

        await Assert.That(diag.ToString()).IsEmpty();
        await Assert.That(loadedFrom).IsEqualTo(child);
        // A list the child sets replaces the parent's, an empty one included; thresholds merge key by key.
        await Assert.That(cfg.ExcludeOperators).IsEmpty();
        await Assert.That(cfg.ExcludedCategories()).IsEmpty();
        await Assert.That(cfg.Operators).IsEquivalentTo(["numeric-literals"]);
        await Assert.That(cfg.IgnoreMethods).IsEquivalentTo(["*Exception.ctor", "Dispose"]);
        await Assert.That(cfg.Workers).IsEqualTo(4);
        await Assert.That(cfg.Thresholds?.High).IsEqualTo(100);
        await Assert.That(cfg.Thresholds?.Break).IsEqualTo(90);
        await Assert.That(cfg.MsbuildProperties).IsNotNull();
        await Assert.That(cfg.MsbuildProperties!["enablesourcelink"]).IsNull();
        await Assert.That(cfg.MsbuildProperties.ContainsKey("EnableSourceLink")).IsFalse();
        await Assert.That(cfg.MsbuildProperties["MyFlag"]).IsEqualTo("from-parent");
        await Assert.That(cfg.MsbuildProperties["Extra"]).IsEqualTo("from-child");
    }

    [Test]
    public async Task Extends_inherits_every_key()
    {
        // Every key the loader reads, set in the parent: a key added later inherits with no change to the merge.
        Write("base/parent.json",
            """
            {
              "projects": ["src/Foo/Foo.csproj"],
              "test-projects": ["test/Foo.Tests/Foo.Tests.csproj"],
              "test-assembly": "bin/Foo.Tests.dll",
              "json-report": "out/report.json",
              "sarif-report": "out/report.sarif",
              "html-report": "out/report.html",
              "history": "out/history.bin",
              "filter": "Foo.Bar",
              "files": ["Window*.cs"],
              "exclude-files": ["**/*DbGen.fs"],
              "test-classes": ["Foo.Tests.BarTests"],
              "exclude-test-classes": ["*EndToEnd*"],
              "exclude-tests": ["BarTests.Slow_one"],
              "exclude-test-categories": ["Slow", "Kind=Net"],
              "since": "origin/main",
              "host": "xunit",
              "target-framework": "net10.0",
              "configuration": "Release",
              "msbuild-properties": { "EnableSourceLink": "true", "MyFlag": "1" },
              "workers": 4,
              "timeout": 12,
              "audit-percent": 25,
              "recheck": false,
              "data-detail": true,
              "operators": ["guard-removal"],
              "ignore-methods": ["Dispose"],
              "exclude-operators": ["string"],
              "include-generated": true,
              "reuse": true,
              "await-guard": false,
              "precompile": false,
              "optimize": false,
              "thresholds": { "high": 80, "break": 60 }
            }
            """);
        var child = Write("child.json", """{ "extends": "base/parent.json" }""");

        var parent = MutationConfig.Load(Path.Combine(_root, "base", "parent.json"), _root, out _, new StringWriter());
        var cfg = MutationConfig.Load(child, _root, out _, new StringWriter());
        cfg.Extends = null;

        await Assert.That(cfg.ToJson()).IsEqualTo(parent.ToJson());
    }

    [Test]
    public async Task Each_config_in_a_chain_resolves_its_own_paths()
    {
        // The parent sits outside .mutato/, so its paths are relative to its own folder; the child's, inside .mutato/,
        // are relative to the repo root.
        Write("shared/mutato.json",
            """{ "test-projects": ["../test/Foo.Tests/Foo.Tests.csproj"], "json-report": "out/report.json" }""");
        var child = Write(".mutato/config.json",
            """{ "extends": "../shared/mutato.json", "projects": ["src/Foo/Foo.csproj"] }""");

        var cfg = MutationConfig.Load(null, _root, out var loadedFrom, new StringWriter());

        await Assert.That(loadedFrom).IsEqualTo(child);
        await Assert.That(cfg.Projects).IsEquivalentTo([Path.Combine(_root, "src", "Foo", "Foo.csproj")]);
        await Assert.That(cfg.TestProjects).IsEquivalentTo([
            Path.Combine(_root, "test", "Foo.Tests", "Foo.Tests.csproj")
        ]);
        await Assert.That(cfg.JsonReport).IsEqualTo(Path.Combine(_root, "shared", "out", "report.json"));
    }

    [Test]
    public async Task An_empty_list_clears_an_inherited_one()
    {
        Write(".mutato/config.json", """{ "projects": ["src/Foo/Foo.csproj"], "files": ["Foo*.cs"] }""");
        var child = Write(".mutato/config.all.json", """{ "extends": "config.json", "projects": [], "files": [] }""");

        var cfg = MutationConfig.Load(child, _root, out _, new StringWriter());

        await Assert.That(cfg.Projects).IsNull();
        await Assert.That(cfg.Files).IsEmpty();
    }

    [Test]
    public async Task Unknown_keys_name_the_file_they_came_from()
    {
        var parent = Write(".mutato/config.json",
            """{ "wrokers": 2, "thresholds": { "low": 50 }, "exclude-operators": ["nope"] }""");
        var child = Write(".mutato/config.testing.json", """{ "extends": "config.json", "colour": "red" }""");

        var diag = new StringWriter();
        MutationConfig.Load(child, _root, out _, diag);

        var lines = diag.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        await Assert.That(lines).Count().IsEqualTo(4);
        await Assert.That(lines.Single(l => l.Contains("'colour'"))).StartsWith($"warning: {child}:");
        await Assert.That(lines.Single(l => l.Contains("'wrokers'"))).StartsWith($"warning: {parent}:");
        await Assert.That(lines.Single(l => l.Contains("'thresholds.low'"))).StartsWith($"warning: {parent}:");
        await Assert.That(lines.Single(l => l.Contains("'nope'"))).StartsWith($"warning: {parent}:");
    }

    [Test]
    public async Task A_renamed_key_in_a_parent_is_refused_naming_the_parent()
    {
        var parent = Write(".mutato/config.json", """{ "tf": "net8.0" }""");
        var child = Write(".mutato/config.testing.json", """{ "extends": "config.json" }""");

        await Assert.That(() => MutationConfig.Load(child, _root, out _, new StringWriter()))
            .Throws<ExitException>()
            .WithMessageContaining($"invalid config {parent}: 'tf' was renamed to 'target-framework'");
        await Assert.That(MutationConfig.Peek(child, _root).Problem!)
            .Contains($"invalid config {parent}: 'tf' was renamed to 'target-framework'");
    }

    [Test]
    public async Task An_extends_cycle_is_refused()
    {
        var a = Write(".mutato/a.json", """{ "extends": "b.json" }""");
        var b = Write(".mutato/b.json", """{ "extends": "a.json" }""");

        await Assert.That(() => MutationConfig.Load(a, _root, out _, new StringWriter()))
            .Throws<ExitException>()
            .WithMessageContaining($"extends goes round in a circle: {a} → {b} → {a}");

        var self = Write(".mutato/self.json", """{ "extends": "self.json" }""");
        await Assert.That(() => MutationConfig.Load(self, _root, out _, new StringWriter()))
            .Throws<ExitException>()
            .WithMessageContaining($"extends goes round in a circle: {self} → {self}");
    }

    [Test]
    public async Task A_missing_parent_is_refused()
    {
        var child = Write(".mutato/config.json", """{ "extends": "base.json" }""");

        await Assert.That(() => MutationConfig.Load(null, _root, out _, new StringWriter()))
            .Throws<ExitException>()
            .WithMessageContaining(
                $"invalid config {child}: extends 'base.json', but {Path.Combine(_root, ".mutato", "base.json")} doesn't exist");
        await Assert.That(MutationConfig.Peek(null, _root).Problem!).Contains("extends 'base.json'");
    }

    [Test]
    public async Task A_parent_that_isnt_a_path_is_refused()
    {
        var child = Write(".mutato/config.json", """{ "extends": "bad\u0000.json" }""");

        await Assert.That(() => MutationConfig.Load(null, _root, out _, new StringWriter()))
            .Throws<ExitException>()
            .WithMessageContaining($"invalid config {child}: extends 'bad\0.json' isn't a usable path");
        await Assert.That(MutationConfig.Peek(null, _root).Problem!).Contains("isn't a usable path");
    }

    [Test]
    public async Task A_path_key_that_isnt_a_path_is_refused_naming_its_file()
    {
        var parent = Write(".mutato/base.json", """{ "json-report": "bad\u0000.json" }""");
        var child = Write(".mutato/config.json", """{ "extends": "base.json" }""");

        await Assert.That(() => MutationConfig.Load(null, _root, out _, new StringWriter()))
            .Throws<ExitException>()
            .WithMessageContaining($"invalid config {parent}: a path in it isn't usable");
        await Assert.That(MutationConfig.Peek(child, _root).Problem!).Contains($"invalid config {parent}");
    }

    [Test]
    public async Task No_config_anywhere_is_a_valid_empty_config()
    {
        var cfg = MutationConfig.Load(null, _root, out var loadedFrom);

        await Assert.That(loadedFrom).IsNull();
        await Assert.That(cfg.Projects).IsNull();
    }
}
