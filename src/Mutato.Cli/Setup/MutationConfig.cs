using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Presentation;

namespace Mutato.Cli.Setup;

// The config file (`.mutato/config.json`, or `.mutato/config.jsonc`). Keys share the CLI's vocabulary (`test-projects`,
// `target-framework`, …), with two differences: a list key is plural where its repeatable flag is singular
// (`projects` / `--project`), and a key whose value is a path or a unit says so where the flag is shorter
// (`json-report` / `--json`, `audit-percent` / `--audit`). The source-generated ConfigJsonContext maps them with a
// kebab-case naming policy, so a property's name IS its key (GatedOperators' names follow the same rule).
// Every field is nullable so "unset" is distinguishable from "set to the default" — CLI
// flags always win over the file. Relative paths resolve against the
// config file's directory, EXCEPT from inside `.mutato/`, where the parent (the repo
// root) is the anchor — the committed config points at sources, not at siblings of
// itself. A list is always a JSON array, even of one entry. A config can inherit another's keys (`extends`).
internal sealed class MutationConfig
{
    /// <summary>Where the config's JSON Schema is published (web/public/schema/v1/config.json).
    /// Besides completion and validation it carries VS Code's <c>allowComments</c> and
    /// <c>allowTrailingCommas</c>, so the JSONC the loader accepts isn't flagged as an error.
    /// The version is the config FORMAT's, not mutato's: a new key goes into v1 in place;
    /// once mutato is released, a breaking change (a key removed or renamed, a type narrowed or changed) starts v2 —
    /// this constant moves to it, and v1 stays published for repos whose committed config still
    /// links it. Before the first release v1 is changed in place.</summary>
    public const string SchemaUrl = "https://mutato.dev/schema/v1/config.json";

    /// <summary>The `$schema` key: for editors only, ignored by the loader.</summary>
    [JsonPropertyName("$schema")]
    public string? Schema
    {
        get; set;
    }
    /// <summary>The config this one inherits from (<c>extends</c>): a path relative to this file's own folder. Its keys
    /// apply unless this file sets them (<see cref="Inherit(MutationConfig, MutationConfig)"/>).</summary>
    public string? Extends
    {
        get; set;
    }

    /// <summary>The targets (ADR 0002): an array, even of one.</summary>
    public string[]? Projects
    {
        get; set;
    }
    /// <summary>The suites, scored one after another in this order (ADR 0002): an array, even of one.</summary>
    public string[]? TestProjects
    {
        get; set;
    }
    /// <summary>A prebuilt test assembly (.dll) to run instead of building a test project.</summary>
    public string? TestAssembly
    {
        get; set;
    }
    public string? Filter
    {
        get; set;
    }
    /// <summary>Source-file globs to mutate (<c>--files</c>).</summary>
    public string[]? Files
    {
        get; set;
    }
    /// <summary>Source-file globs never to mutate (<c>--exclude-files</c>): the place for a repo to say once that its
    /// checked-in generator output isn't its code. Not a scope: it applies whatever <see cref="Files"/> says.</summary>
    public string[]? ExcludeFiles
    {
        get; set;
    }
    /// <summary>Git ref for incremental runs (--since), or <c>auto</c>: a ref name, never a path — not
    /// resolved against the config directory.</summary>
    public string? Since
    {
        get; set;
    }
    /// <summary>Test classes to run (patterns, see <see cref="TestSelection"/>).</summary>
    public string[]? TestClasses
    {
        get; set;
    }
    /// <summary>Test classes never to run (patterns, see <see cref="TestSelection"/>) — the place
    /// for a repo to say once that its slow end-to-end tests don't decide verdicts.</summary>
    public string[]? ExcludeTestClasses
    {
        get; set;
    }
    /// <summary>Single tests never to run, by class and method (patterns, see <see cref="TestSelection"/>).</summary>
    public string[]? ExcludeTests
    {
        get; set;
    }
    /// <summary>Test categories never to run, or other traits as name=value (see <see cref="TestCategory"/>).</summary>
    public string[]? ExcludeTestCategories
    {
        get; set;
    }
    public string? Host
    {
        get; set;
    }
    /// <summary>The target framework to build (<c>--target-framework</c>, alias <c>--tf</c>).</summary>
    public string? TargetFramework
    {
        get; set;
    }
    /// <summary>MSBuild configuration (--configuration, default Debug).</summary>
    public string? Configuration
    {
        get; set;
    }
    /// <summary>MSBuild global properties passed to every build and property evaluation (--msbuild-property / -p).
    /// A string value passes <c>/p:Name=Value</c> (overriding mutato's non-authoritative default of the same name);
    /// <c>null</c> omits a default or inherited property so the project's own MSBuild settings decide.</summary>
    public Dictionary<string, string?>? MsbuildProperties
    {
        get; set;
    }
    public int? Workers
    {
        get; set;
    }
    public int? Timeout
    {
        get; set;
    }
    /// <summary>Isolation audit sample, in percent of the warm mutants (0 = off).</summary>
    public int? AuditPercent
    {
        get; set;
    }
    /// <summary>Run the unmutated suite twice at baseline and diff the two passes (default: on).</summary>
    public bool? Recheck
    {
        get; set;
    }
    public bool? DataDetail
    {
        get; set;
    }
    /// <summary>The opt-in operators to turn on, by their flag names (<c>guard-removal</c>, <c>numeric-literals</c>;
    /// <see cref="OperatorNames"/>). A list, so promoting or retiring an operator leaves no dead key behind: a name
    /// the loader doesn't know is warned about, never fatal.</summary>
    public string[]? Operators
    {
        get; set;
    }
    /// <summary>Method globs whose calls get no mutants, in Stryker.NET's ignore-methods
    /// syntax (`*Exception.ctor`, `MyLib.*.Throw*`), so `init --from-stryker` imports the
    /// list as-is. Config-only: no CLI flag. C# targets only.</summary>
    public string[]? IgnoreMethods
    {
        get; set;
    }
    /// <summary>The operators that make no mutants (ADR 0004), by the names <see cref="MutationOperators"/> takes
    /// (<c>block-removal</c>, <c>string</c>): a policy for the whole project, where a disable comment covers code. A
    /// name the loader doesn't know is warned about. Config-only: no CLI flag. C# targets only.</summary>
    public string[]? ExcludeOperators
    {
        get; set;
    }

    /// <summary>The catalog categories <see cref="ExcludeOperators"/> names, each once; an unknown name, which the
    /// loader warned about, names none.</summary>
    public IReadOnlyList<string> ExcludedCategories() =>
        [.. (ExcludeOperators ?? []).OfType<string>().Select(MutationOperators.Category).OfType<string>().Distinct()];
    public bool? IncludeGenerated
    {
        get; set;
    }
    /// <summary>Where to write the Stryker-schema JSON report (<c>--json</c>).</summary>
    public string? JsonReport
    {
        get; set;
    }
    /// <summary>Where to write the SARIF 2.1.0 log of the test gaps (<c>--sarif</c>).</summary>
    public string? SarifReport
    {
        get; set;
    }
    /// <summary>Where to write the HTML report (<c>--html</c>).</summary>
    public string? HtmlReport
    {
        get; set;
    }
    /// <summary>The run history file: last run's verdicts and killers, read to try known killers first
    /// and merged back at the end. Default: in the user's cache (<see cref="HistoryStore.DefaultPath"/>), shared by
    /// every clone and worktree of the repository.</summary>
    public string? History
    {
        get; set;
    }
    /// <summary>Take steady survivors and repeated hangs from the run history when their code is unchanged, running a
    /// survivor against only its new or changed covering tests: true does, false takes nothing from the history but which test runs first. Default: neither (<see cref="ReuseMode.Shortcuts"/>).</summary>
    public bool? Reuse
    {
        get; set;
    }
    /// <summary>Route the target's waits on a task through the deadline guard. Default: on.</summary>
    public bool? AwaitGuard
    {
        get; set;
    }
    /// <summary>Precompile the suite's assemblies with crossgen2 before the run (<see cref="Mutato.Cli.Build.Precompile"/>). Default: on.</summary>
    public bool? Precompile
    {
        get; set;
    }
    /// <summary>Compile the instrumented C# projects with optimizations, keeping the configuration's defines
    /// (<see cref="Mutato.InstrumentationRequest.Optimize"/>). Default: on.</summary>
    public bool? Optimize
    {
        get; set;
    }
    public ThresholdConfig? Thresholds
    {
        get; set;
    }

    public sealed class ThresholdConfig
    {
        public int? High
        {
            get; set;
        }
        public int? Break
        {
            get; set;
        }
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? UnknownKeys
        {
            get; set;
        }
    }

    /// <summary>Every name <see cref="Operators"/> takes: <c>numeric-literals</c>, then the gated operators'.</summary>
    public static readonly IReadOnlyList<string> OperatorNames =
        [NumericLiteralsOperator, .. GatedOperators.All.Select(GatedOperators.Name)];

    /// <summary>The <see cref="Operators"/> name of <c>--numeric-literals</c>.</summary>
    public const string NumericLiteralsOperator = "numeric-literals";

    /// <summary>Whether <see cref="Operators"/> turns <paramref name="name"/> on.</summary>
    public bool HasOperator(string name) => Operators?.Contains(name, StringComparer.Ordinal) ?? false;

    /// <summary>Keys the file carried that no property claims — warned about, never fatal.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownKeys
    {
        get; set;
    }

    // Load config from `explicitPath` (--config), else `.mutato/config.json` or `.mutato/config.jsonc`. No file →
    // empty config (zero-config is valid). A missing explicit file, both default names, a malformed file, or a broken
    // `extends` chain → hard error (the user asked for a config that isn't usable). `diag` receives non-fatal warnings
    // (unknown keys), each naming the file it is about; it defaults to stderr.
    public static MutationConfig Load(
        string? explicitPath,
        string baseDir,
        out string? loadedFrom,
        TextWriter? diag = null)
    {
        diag ??= Out.Errors;
        loadedFrom = null;
        string path;
        if (explicitPath is not null)
        {
            path = Path.GetFullPath(explicitPath);
            if (!File.Exists(path))
            {
                throw ExitException.Refused($"config not found: {path}");
            }
        }
        else
        {
            switch (MutatoDir.ExistingConfigs(baseDir))
            {
                case []:
                    return new MutationConfig();
                case [var one]:
                    path = one;
                    break;
                default:
                    throw ExitException.Refused(MutatoDir.BothConfigsRefusal);
            }
        }

        var cfg = ReadChain(path, diag);
        loadedFrom = path;
        return cfg;
    }

    /// <summary>The config a run in <paramref name="baseDir"/> would read, without any of <see cref="Load"/>'s exits or
    /// warnings, for a caller that only peeks at it: the file (null when there is none), the merged config (null when
    /// there is none or a run would refuse it) and, when a run would refuse it, why.</summary>
    internal static (string? Path, MutationConfig? Config, string? Problem) Peek(string? explicitPath, string baseDir)
    {
        string path;
        if (explicitPath is not null)
        {
            path = Path.GetFullPath(explicitPath, baseDir);
            if (!File.Exists(path))
            {
                return (path, null, $"config not found: {path}");
            }
        }
        else
        {
            switch (MutatoDir.ExistingConfigs(baseDir))
            {
                case []:
                    return (null, null, null);
                case [var one]:
                    path = one;
                    break;
                case var both:
                    return (both[0], null, MutatoDir.BothConfigsRefusal);
            }
        }

        try
        {
            return (path, ReadChain(path, TextWriter.Null), null);
        }
        catch (ExitException e)
        {
            return (path, null, e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (path, null, $"invalid config {path}: {e.Message}");
        }
    }

    /// <summary><paramref name="path"/> and every config it extends, merged: each file's warnings name that file, and
    /// each file's relative paths resolve as they would if it were read alone.</summary>
    static MutationConfig ReadChain(string path, TextWriter diag)
    {
        var chain = new List<string>();
        var configs = new List<MutationConfig>();
        for (string? at = path; at is not null;)
        {
            if (chain.Contains(at, PathCanon.Comparer))
            {
                throw ExitException.Refused(
                    $"invalid config {path}: extends goes round in a circle: {string.Join(" → ", chain.Append(at))}");
            }
            chain.Add(at);
            var cfg = ReadOne(at, diag);
            configs.Add(cfg);
            at = cfg.Extends is null ? null : Parent(at, cfg.Extends);
        }

        var merged = configs[0];
        foreach (var parent in configs.Skip(1))
        {
            Inherit(merged, parent);
        }

        // An empty list (the way a config clears one it inherits) means the key is unset.
        merged.Projects = merged.Projects is { Length: > 0 } projects ? projects : null;
        merged.TestProjects = merged.TestProjects is { Length: > 0 } suites ? suites : null;
        return merged;
    }

    static string Parent(string child, string extends)
    {
        if (extends.Trim().Length == 0)
        {
            throw ExitException.Refused($"invalid config {child}: extends is empty: name the config to inherit from");
        }
        string parent;
        try
        {
            parent = Path.GetFullPath(extends, Path.GetDirectoryName(child)!);
        }
        catch (ArgumentException)
        {
            throw ExitException.Refused($"invalid config {child}: extends '{extends}' isn't a usable path");
        }
        return File.Exists(parent)
            ? parent
            : throw ExitException.Refused($"invalid config {child}: extends '{extends}', but {parent} doesn't exist");
    }

    /// <summary>One config file, read alone: its warnings, and its relative paths made absolute.</summary>
    static MutationConfig ReadOne(string path, TextWriter diag)
    {
        MutationConfig cfg;
        try
        {
            cfg = Deserialize(File.ReadAllText(path)) ?? new MutationConfig();
        }
        catch (JsonException e)
        {
            throw ExitException.Refused($"invalid config {path}: {e.Message}");
        }

        // A key renamed before the first release fails rather than warning: ignoring `project` would let the
        // run auto-discover a different target than the config names.
        if (cfg.RenamedKeyErrors() is { Count: > 0 } renamed)
        {
            throw ExitException.Refused(renamed.Select(error => $"invalid config {path}: {error}"));
        }

        // Unknown keys and operator names warn instead of silently doing nothing (or failing on a config
        // written for a newer mutato).
        foreach (var (key, _) in cfg.UnknownKeys ?? [])
        {
            WarnUnknown(diag, path, key);
        }
        foreach (var (key, _) in cfg.Thresholds?.UnknownKeys ?? [])
        {
            WarnUnknown(diag, path, $"thresholds.{key}");
        }
        foreach (var op in (cfg.Operators ?? []).Where(o => !OperatorNames.Contains(o, StringComparer.Ordinal)))
        {
            diag.WriteLine(
                $"warning: {path}: unknown operator '{op}' ignored (one of: {string.Join(", ", OperatorNames)})");
        }
        // A JSON null in the list reads as a null entry: it names nothing, so it's warned about like a misspelling.
        foreach (var op in (cfg.ExcludeOperators ?? []).Where(o => o is null || MutationOperators.Category(o) is null))
        {
            diag.WriteLine($"warning: {path}: exclude-operators: unknown operator '{op}' ignored (one of: "
                + $"{string.Join(", ", MutationOperators.Categories.Select(MutationOperators.Name))})");
        }

        var dir = Path.GetDirectoryName(path)!;
        if (string.Equals(Path.GetFileName(dir), MutatoDir.Name, StringComparison.OrdinalIgnoreCase))
        {
            dir = Path.GetDirectoryName(dir) is { Length: > 0 } parent ? parent : dir;
        }
        try
        {
            cfg.Projects = cfg.Projects?.Select(p => Abs(p, dir)).OfType<string>().ToArray();
            cfg.TestProjects = cfg.TestProjects?.Select(p => Abs(p, dir)).OfType<string>().ToArray();
            cfg.TestAssembly = Abs(cfg.TestAssembly, dir);
            cfg.JsonReport = Abs(cfg.JsonReport, dir);
            cfg.SarifReport = Abs(cfg.SarifReport, dir);
            cfg.HtmlReport = Abs(cfg.HtmlReport, dir);
            cfg.History = Abs(cfg.History, dir);
        }
        catch (ArgumentException e)
        {
            throw ExitException.Refused($"invalid config {path}: a path in it isn't usable: {e.Message}");
        }
        return cfg;
    }

    /// <summary>Fill every key <paramref name="child"/> leaves unset from <paramref name="parent"/>: a value or a list
    /// the child sets replaces the parent's (an empty list included), and an object (<c>thresholds</c>) is merged key by
    /// key. Unknown keys are kept from both, for <see cref="RenamedKeyErrors"/>.</summary>
    static void Inherit(MutationConfig child, MutationConfig parent) =>
        Inherit(child, parent, ConfigJsonContext.Default.MutationConfig);

    static void Inherit(object child, object parent, JsonTypeInfo info)
    {
        foreach (var key in info.Properties)
        {
            if (key.Get is not { } get || key.Set is not { } set || get(parent) is not { } theirs)
            {
                continue;
            }

            var mine = get(child);
            if (mine is null)
            {
                set(child, theirs);
            }
            else if (mine is Dictionary<string, JsonElement> unknown)
            {
                foreach (var (name, value) in (Dictionary<string, JsonElement>)theirs)
                {
                    unknown.TryAdd(name, value);
                }
            }
            else if (mine is Dictionary<string, string?> mineProps)
            {
                var present = new HashSet<string>(mineProps.Keys, StringComparer.OrdinalIgnoreCase);
                foreach (var (name, value) in (Dictionary<string, string?>)theirs)
                {
                    if (present.Add(name))
                    {
                        mineProps[name] = value;
                    }
                }
            }
            else if (ConfigJsonContext.Default.GetTypeInfo(key.PropertyType) is { Kind: JsonTypeInfoKind.Object } nested)
            {
                Inherit(mine, theirs, nested);
            }
        }
    }

    static MutationConfig? Deserialize(string json) =>
        JsonSerializer.Deserialize(json, ConfigJsonContext.Default.MutationConfig);

    /// <summary>The config as `.mutato/config.json` text — what `mutato init` writes.</summary>
    internal string ToJson() => JsonSerializer.Serialize(
            this,
            ConfigJsonContext.Default.MutationConfig) + Environment.NewLine;

    /// <summary>Keys renamed before the first release, old → new: a config still using one is refused with the new
    /// name rather than having the key ignored.</summary>
    internal static readonly IReadOnlyDictionary<string, string> RenamedKeys = new Dictionary<string, string>
    {
        ["project"] = "projects",
        ["test-project"] = "test-projects",
        ["tests"] = "test-assembly",
        ["test-class"] = "test-classes",
        ["exclude-test-class"] = "exclude-test-classes",
        ["exclude-test"] = "exclude-tests",
        ["exclude-test-category"] = "exclude-test-categories",
        ["tf"] = "target-framework",
        ["audit"] = "audit-percent",
        ["json"] = "json-report",
        ["html"] = "html-report",
    };

    /// <summary>One message per renamed key the file still uses (<see cref="RenamedKeys"/>); empty when none.</summary>
    internal List<string> RenamedKeyErrors() =>
    [
        .. (UnknownKeys ?? []).Keys
            .Where(RenamedKeys.ContainsKey)
            .Select(key => $"'{key}' was renamed to '{RenamedKeys[key]}'")
    ];

    static void WarnUnknown(TextWriter diag, string path, string key) =>
        diag.WriteLine(
            $"warning: {path}: unknown key '{key}' ignored (see https://mutato.dev/docs/configuration for the keys)");

    static string? Abs(string? p, string dir) => string.IsNullOrEmpty(p)
        ? null
        : Path.GetFullPath(Path.Combine(dir, p));
}

// Source-generated (de)serializers. Comments and trailing commas are tolerated on read so a
// hand-edited config doesn't fail over JSONC habits; type mismatches and out-of-range
// numbers surface as a JsonException naming the key's path.
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.KebabCaseLower,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(MutationConfig))]
internal sealed partial class ConfigJsonContext : JsonSerializerContext;
