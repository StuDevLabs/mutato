using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mutato.Cli;

// The config file (`.mutato/config.json` — #224). Keys share the CLI's vocabulary (`test-projects`,
// `target-framework`, …), with two differences: a list key is plural where its repeatable flag is singular
// (`projects` / `--project`), and a key whose value is a path or a unit says so where the flag is shorter
// (`json-report` / `--json`, `audit-percent` / `--audit`). The source-generated ConfigJsonContext maps them with a
// kebab-case naming policy, so a property's name IS its key (GatedOperators' names follow the same rule).
// Every field is nullable so "unset" is distinguishable from "set to the default" — CLI
// flags always win over the file. Relative paths resolve against the
// config file's directory, EXCEPT from inside `.mutato/`, where the parent (the repo
// root) is the anchor — the committed config points at sources, not at siblings of
// itself. A list is always a JSON array, even of one entry.
public sealed class MutationConfig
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
    /// <summary>Git ref for incremental runs (--since): a ref name, never a path — not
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
    public string? Host
    {
        get; set;
    }
    /// <summary>The target framework to build (<c>--target-framework</c>, alias <c>--tf</c>).</summary>
    public string? TargetFramework
    {
        get; set;
    }
    /// <summary>MSBuild configuration (--configuration, default Debug). See #389.</summary>
    public string? Configuration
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
    /// <summary>Isolation audit sample, in percent of the warm mutants (0 = off). See #170.</summary>
    public int? AuditPercent
    {
        get; set;
    }
    /// <summary>Run the unmutated suite twice at baseline and diff the two passes (default: on). See #170.</summary>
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
    /// list as-is (#466). Config-only: no CLI flag. C# targets only.</summary>
    public string[]? IgnoreMethods
    {
        get; set;
    }
    public bool? IncludeGenerated
    {
        get; set;
    }
    /// <summary>Where to write the Stryker-schema JSON report (<c>--json</c>).</summary>
    public string? JsonReport
    {
        get; set;
    }
    /// <summary>Where to write the HTML report (<c>--html</c>).</summary>
    public string? HtmlReport
    {
        get; set;
    }
    /// <summary>The run history file (#501): last run's verdicts and killers, read to try known killers first
    /// and merged back at the end. Default: in the user's cache (<see cref="HistoryStore.DefaultPath"/>), shared by
    /// every worktree of the clone.</summary>
    public string? History
    {
        get; set;
    }
    /// <summary>Take steady verdicts from the run history when their code and covering tests are unchanged (#502).
    /// Default: on.</summary>
    public bool? Reuse
    {
        get; set;
    }
    /// <summary>Route the target's waits on a task through the deadline guard (#540). Default: on.</summary>
    public bool? AwaitGuard
    {
        get; set;
    }
    /// <summary>Precompile the suite's assemblies with crossgen2 before the run (<see cref="Mutato.Cli.Precompile"/>). Default: on.</summary>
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
        /// <summary>The score <c>high</c> and <c>break</c> compare against: <c>covered</c> (the default) or
        /// <c>all</c>, which counts NoCoverage as survived as Stryker does (#575). See <see cref="ScoreBasis"/>.</summary>
        public string? Basis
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

    // Load config from `explicitPath` (--config), else `.mutato/config.json`. No file → empty config (zero-config is
    // valid). Missing explicit file or a malformed file → hard error (the user asked for a
    // config that isn't usable). `diag` receives non-fatal warnings (unknown keys); it
    // defaults to stderr.
    public static MutationConfig Load(
        string? explicitPath,
        string baseDir,
        out string? loadedFrom,
        TextWriter? diag = null)
    {
        diag ??= Console.Error;
        loadedFrom = null;
        string? path;
        if (explicitPath is not null)
        {
            path = Path.GetFullPath(explicitPath);
            if (!File.Exists(path))
            {
                Console.Error.WriteLine($"config not found: {path}");
                Environment.Exit(1);
            }
        }
        else
        {
            path = MutatoDir.ConfigPath(baseDir);
            if (!File.Exists(path))
            {
                return new MutationConfig();
            }
        }

        MutationConfig cfg;
        try
        {
            var json = File.ReadAllText(path);
            // A key renamed before the first release fails rather than warning: ignoring `project` would let the
            // run auto-discover a different target than the config names. Checked before deserializing, so a config
            // from before the renames gets every fix in one run, not one per run (#768).
            if (UpgradeErrors(json) is { Count: > 0 } errors)
            {
                foreach (var error in errors)
                {
                    Console.Error.WriteLine($"invalid config {path}: {error}");
                }
                Environment.Exit(1);
            }
            cfg = Deserialize(json) ?? new MutationConfig();
        }
        catch (JsonException e)
        {
            Console.Error.WriteLine($"invalid config {path}: {e.Message}");
            Environment.Exit(1);
            throw; // unreachable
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

        var dir = Path.GetDirectoryName(path)!;
        if (string.Equals(Path.GetFileName(dir), MutatoDir.Name, StringComparison.OrdinalIgnoreCase))
        {
            dir = Path.GetDirectoryName(dir) is { Length: > 0 } parent ? parent : dir;
        }
        cfg.Projects = cfg.Projects?.Select(p => Abs(p, dir)).OfType<string>().ToArray() is { Length: > 0 } projects
            ? projects
            : null;
        cfg.TestProjects = cfg.TestProjects?.Select(p => Abs(p, dir)).OfType<string>().ToArray() is
        {
            Length: > 0
        } suites
            ? suites
            : null;
        cfg.TestAssembly = Abs(cfg.TestAssembly, dir);
        cfg.JsonReport = Abs(cfg.JsonReport, dir);
        cfg.HtmlReport = Abs(cfg.HtmlReport, dir);
        cfg.History = Abs(cfg.History, dir);
        loadedFrom = path;
        return cfg;
    }

    /// <summary>The config a run in <paramref name="baseDir"/> would read, without any of <see cref="Load"/>'s exits or
    /// warnings: for a caller that only peeks at it (a detached start asking whether it names a scope, #641). Null when
    /// there is none, or it can't be read. <paramref name="errors"/> gets what <see cref="Load"/> would refuse it for
    /// (<see cref="UpgradeErrors"/>); the config may still be null when there are some.</summary>
    internal static MutationConfig? TryPeek(string? explicitPath, string baseDir, out List<string> errors)
    {
        errors = [];
        var path = explicitPath is not null
            ? Path.GetFullPath(explicitPath, baseDir)
            : MutatoDir.ConfigPath(baseDir);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            var json = File.ReadAllText(path);
            errors = UpgradeErrors(json);
            return Deserialize(json);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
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
        // init wrote `tests-project` until Nov 29 (#768); it went through `test-project` on the way.
        ["tests-project"] = "test-projects",
        ["test-project"] = "test-projects",
        ["tests"] = "test-assembly",
        ["test-class"] = "test-classes",
        ["exclude-test-class"] = "exclude-test-classes",
        ["tf"] = "target-framework",
        ["audit"] = "audit-percent",
        ["json"] = "json-report",
        ["html"] = "html-report",
    };

    /// <summary>The keys that take a list (a JSON array, even of one entry).</summary>
    static readonly HashSet<string> ListKeys =
    [
        .. ConfigJsonContext.Default.MutationConfig.Properties
            .Where(p => p.PropertyType == typeof(string[]))
            .Select(p => p.Name)
    ];

    /// <summary>Every reason <see cref="Load"/> refuses a config that parses, one message each, read from the JSON
    /// itself so a type error elsewhere can't hide them: a renamed key (<see cref="RenamedKeys"/>), and one value
    /// where a list goes, with the array to write instead. Empty when none. Throws <see cref="JsonException"/> on
    /// malformed JSON.</summary>
    internal static List<string> UpgradeErrors(string json)
    {
        using var doc = JsonDocument.Parse(json, DocumentOptions);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return [];
        }
        List<string> errors = [];
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            var renamed = RenamedKeys.GetValueOrDefault(prop.Name);
            var oneValue = ListKeys.Contains(renamed ?? prop.Name)
                && prop.Value.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null);
            var shape = oneValue ? $"takes a list: [{prop.Value.GetRawText()}]" : null;
            if (renamed is not null)
            {
                errors.Add(shape is null
                    ? $"'{prop.Name}' was renamed to '{renamed}'"
                    : $"'{prop.Name}' was renamed to '{renamed}', which {shape}");
            }
            else if (shape is not null)
            {
                errors.Add($"'{prop.Name}' {shape}");
            }
        }
        return errors;
    }

    static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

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
