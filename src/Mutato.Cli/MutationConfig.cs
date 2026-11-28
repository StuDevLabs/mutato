using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mutato.Cli;

// The config file (`.mutato/config.json` — #224). Keys mirror the CLI flag names
// (`tests-project`, `test-class`, …) so `mutato --help` and the config share one
// vocabulary: the source-generated ConfigJsonContext maps them with a kebab-case naming
// policy, so a property's name IS its key (GatedOperators' names follow the same rule).
// Every field is nullable so "unset" is distinguishable from "set to the default" — CLI
// flags always win over the file. Relative paths resolve against the
// config file's directory, EXCEPT from inside `.mutato/`, where the parent (the repo
// root) is the anchor — the committed config points at sources, not at siblings of
// itself. The pre-.mutato shape (`./mutation-config.json`, camelCase keys) still loads
// silently through LegacyConfigJsonContext; `mutato init` migrates it.
public sealed class MutationConfig
{
    /// <summary>Where the config's JSON Schema is published (web/public/schema/v1/config.json).
    /// Besides completion and validation it carries VS Code's <c>allowComments</c> and
    /// <c>allowTrailingCommas</c>, so the JSONC the loader accepts isn't flagged as an error.
    /// The version is the config FORMAT's, not mutato's: a new key goes into v1 in place;
    /// only a breaking change (a key removed or renamed, a type narrowed or changed) starts v2 —
    /// this constant moves to it, and v1 stays published for repos whose committed config still
    /// links it. A type widened so that every v1 config stays valid (<c>project</c> and
    /// <c>tests-project</c> taking an array too, ADR 0002) stays in v1.</summary>
    public const string SchemaUrl = "https://mutato.dev/schema/v1/config.json";

    /// <summary>The `$schema` key: for editors only, ignored by the loader.</summary>
    [JsonPropertyName("$schema")]
    public string? Schema
    {
        get; set;
    }
    /// <summary>The targets: one path, or several (ADR 0002). Written back as a plain string when there is one, so a
    /// config with one target reads as it always has.</summary>
    [JsonConverter(typeof(StringOrArrayConverter))]
    public string[]? Project
    {
        get; set;
    }
    /// <summary>The suites: one test project, or several, scored one after another in this order (ADR 0002). Written
    /// back as a plain string when there is one.</summary>
    [JsonConverter(typeof(StringOrArrayConverter))]
    public string[]? TestsProject
    {
        get; set;
    }
    public string? Tests
    {
        get; set;
    }
    public string? Filter
    {
        get; set;
    }
    public string? Files
    {
        get; set;
    }
    /// <summary>Git ref for incremental runs (--since): a ref name, never a path — not
    /// resolved against the config directory.</summary>
    public string? Since
    {
        get; set;
    }
    /// <summary>Test classes to run (comma-separated patterns, see <see cref="TestSelection"/>).</summary>
    public string? TestClass
    {
        get; set;
    }
    /// <summary>Test classes never to run (comma-separated patterns, see <see cref="TestSelection"/>) — the place
    /// for a repo to say once that its slow end-to-end tests don't decide verdicts.</summary>
    public string? ExcludeTestClass
    {
        get; set;
    }
    public string? Host
    {
        get; set;
    }
    public string? Tf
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
    public int? Audit
    {
        get; set;
    }
    /// <summary>Run the unmutated suite twice at baseline and diff the two passes (default: on). See #170.</summary>
    public bool? Recheck
    {
        get; set;
    }
    public bool? NumericLiterals
    {
        get; set;
    }
    public bool? DataDetail
    {
        get; set;
    }
    /// <summary>Gated F# operators (#191) — each clears both law-gates and fails a Stage-2
    /// floor, so it is opt-in until measured corpus evidence promotes it.</summary>
    public bool? CollectionLiterals
    {
        get; set;
    }
    public bool? PatternConstants
    {
        get; set;
    }
    public bool? ForceConditionals
    {
        get; set;
    }
    public bool? OptionDefaults
    {
        get; set;
    }
    public bool? BlankPredicates
    {
        get; set;
    }
    public bool? GuardRemoval
    {
        get; set;
    }
    public bool? AssignmentRemoval
    {
        get; set;
    }
    public bool? CallRemoval
    {
        get; set;
    }
    public bool? LinqUnwrap
    {
        get; set;
    }
    public bool? MathMethods
    {
        get; set;
    }
    public bool? DateTimeUnits
    {
        get; set;
    }
    public bool? NumericUnary
    {
        get; set;
    }
    public bool? ForIncrements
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
    public bool? SharedOutput
    {
        get; set;
    }
    public string? Json
    {
        get; set;
    }
    public string? Html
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

    public const string LegacyFileName = "mutation-config.json";

    /// <summary>Keys the file carried that no property claims — warned about, never fatal.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownKeys
    {
        get; set;
    }

    // Load config from `explicitPath` (--config), else `.mutato/config.json`, else the
    // legacy `./mutation-config.json`. No file anywhere → empty config (zero-config is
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
            var current = MutatoDir.ConfigPath(baseDir);
            var legacy = Path.Combine(baseDir, LegacyFileName);
            path = File.Exists(current) ? current : File.Exists(legacy) ? legacy : null;
            if (path is null)
            {
                return new MutationConfig();
            }
        }

        // The legacy shape is recognised by its file name: anything else is the current one.
        var isLegacy = string.Equals(Path.GetFileName(path), LegacyFileName, StringComparison.OrdinalIgnoreCase);
        MutationConfig cfg;
        try
        {
            cfg = Deserialize(File.ReadAllText(path), isLegacy) ?? new MutationConfig();
        }
        catch (JsonException e)
        {
            Console.Error.WriteLine($"invalid config {path}: {e.Message}");
            Environment.Exit(1);
            throw; // unreachable
        }

        // Unknown keys warn instead of silently doing nothing (or failing on a config
        // written for a newer mutato). The legacy file loads silently, as it always has.
        if (!isLegacy)
        {
            foreach (var (key, _) in cfg.UnknownKeys ?? [])
            {
                WarnUnknown(diag, path, key);
            }
            foreach (var (key, _) in cfg.Thresholds?.UnknownKeys ?? [])
            {
                WarnUnknown(diag, path, $"thresholds.{key}");
            }
        }

        var dir = Path.GetDirectoryName(path)!;
        if (string.Equals(Path.GetFileName(dir), MutatoDir.Name, StringComparison.OrdinalIgnoreCase))
        {
            dir = Path.GetDirectoryName(dir) is { Length: > 0 } parent ? parent : dir;
        }
        cfg.Project = cfg.Project?.Select(p => Abs(p, dir)).OfType<string>().ToArray() is { Length: > 0 } projects
            ? projects
            : null;
        cfg.TestsProject = cfg.TestsProject?.Select(p => Abs(p, dir)).OfType<string>().ToArray() is
        {
            Length: > 0
        } suites
            ? suites
            : null;
        cfg.Tests = Abs(cfg.Tests, dir);
        cfg.Json = Abs(cfg.Json, dir);
        cfg.Html = Abs(cfg.Html, dir);
        cfg.History = Abs(cfg.History, dir);
        loadedFrom = path;
        return cfg;
    }

    /// <summary>The config a run in <paramref name="baseDir"/> would read, without any of <see cref="Load"/>'s exits or
    /// warnings: for a caller that only peeks at it (a detached start asking whether it names a scope, #641). Null when
    /// there is none, or it can't be read.</summary>
    internal static MutationConfig? TryPeek(string? explicitPath, string baseDir)
    {
        var path = explicitPath is not null
            ? Path.GetFullPath(explicitPath, baseDir)
            : File.Exists(MutatoDir.ConfigPath(baseDir))
                ? MutatoDir.ConfigPath(baseDir)
                : Path.Combine(baseDir, LegacyFileName);
        try
        {
            return File.Exists(path)
                ? Deserialize(File.ReadAllText(path),
                    string.Equals(Path.GetFileName(path), LegacyFileName, StringComparison.OrdinalIgnoreCase))
                : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    static MutationConfig? Deserialize(string json, bool legacy) => legacy
        ? JsonSerializer.Deserialize(json, LegacyConfigJsonContext.Default.MutationConfig)
        : JsonSerializer.Deserialize(json, ConfigJsonContext.Default.MutationConfig);

    /// <summary>The legacy JSON deserialized verbatim — paths left relative — for init's
    /// migration to config.json. Null when the file is malformed (init then writes a
    /// fresh starter instead of failing setup over a broken old file).</summary>
    internal static MutationConfig? TryLoadLegacyRaw(string path)
    {
        try
        {
            // Unknown keys are dropped so init's migrated config doesn't carry them over.
            var cfg = Deserialize(File.ReadAllText(path), legacy: true);
            cfg?.UnknownKeys = null;
            cfg?.Thresholds?.UnknownKeys = null;
            return cfg;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The config as `.mutato/config.json` text — what `mutato init` writes.</summary>
    internal string ToJson() => JsonSerializer.Serialize(
            this,
            ConfigJsonContext.Default.MutationConfig) + Environment.NewLine;

    static void WarnUnknown(TextWriter diag, string path, string key) =>
        diag.WriteLine(
            $"warning: {path}: unknown key '{key}' ignored (keys mirror the CLI flag names — see `mutato --help`)");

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

// The pre-.mutato `./mutation-config.json`: camelCase keys, matched case-insensitively.
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(MutationConfig))]
internal sealed partial class LegacyConfigJsonContext : JsonSerializerContext;

/// <summary>A key that takes one string or an array of them (ADR 0002): read as an array either way, written as a plain
/// string when it holds one, so every config written before the array existed reads, and writes, as it did.</summary>
internal sealed class StringOrArrayConverter : JsonConverter<string[]>
{
    public override string[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return [reader.GetString()!];
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("expected a string or an array of strings");
        }

        var values = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            values.Add(reader.TokenType == JsonTokenType.String
                ? reader.GetString()!
                : throw new JsonException("expected a string or an array of strings"));
        }
        return [.. values];
    }

    public override void Write(Utf8JsonWriter writer, string[] value, JsonSerializerOptions options)
    {
        if (value.Length == 1)
        {
            writer.WriteStringValue(value[0]);
            return;
        }

        writer.WriteStartArray();
        foreach (var v in value)
        {
            writer.WriteStringValue(v);
        }
        writer.WriteEndArray();
    }
}
