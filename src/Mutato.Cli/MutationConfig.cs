using System.Text.Json;
using System.Text.Json.Serialization;
using Tomlyn;
using Tomlyn.Model;

namespace Mutato.Cli;

// The config file (`.mutato/config.toml` — #224). TOML keys mirror the CLI flag names
// (`tests-project`, `test-class`, …) so `mutato --help` and the config share one
// vocabulary. Every field is nullable so "unset" is distinguishable from "set to the
// default" — CLI flags always win over the file. Relative paths resolve against the
// config file's directory, EXCEPT from inside `.mutato/`, where the parent (the repo
// root) is the anchor — the committed config points at sources, not at siblings of
// itself. The pre-.mutato JSON shape (`./mutation-config.json`, camelCase keys) still
// loads silently; `mutato init` migrates it.
public sealed class MutationConfig
{
    public string? Project
    {
        get; set;
    }
    public string? TestsProject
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
    public string? TestClass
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
    /// <summary>Run the unmutated suite twice at baseline and diff the two passes. See #170.</summary>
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
    }

    public const string LegacyFileName = "mutation-config.json";

    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // Load config from `explicitPath` (--config, format by extension), else
    // `.mutato/config.toml`, else the legacy `./mutation-config.json`. No file anywhere →
    // empty config (zero-config is valid). Missing explicit file or a malformed file →
    // hard error (the user asked for a config that isn't usable). `diag` receives
    // non-fatal warnings (unknown keys); it defaults to stderr.
    public static MutationConfig Load(string? explicitPath, string baseDir, out string? loadedFrom, TextWriter? diag = null)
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
            var toml = MutatoDir.ConfigPath(baseDir);
            var legacy = Path.Combine(baseDir, LegacyFileName);
            path = File.Exists(toml) ? toml : File.Exists(legacy) ? legacy : null;
            if (path is null)
            {
                return new MutationConfig();
            }
        }

        var cfg = path.EndsWith(".toml", StringComparison.OrdinalIgnoreCase)
            ? LoadToml(path, diag)
            : LoadJson(path);

        var dir = Path.GetDirectoryName(path)!;
        if (string.Equals(Path.GetFileName(dir), MutatoDir.Name, StringComparison.OrdinalIgnoreCase))
        {
            dir = Path.GetDirectoryName(dir) is { Length: > 0 } parent ? parent : dir;
        }
        cfg.Project = Abs(cfg.Project, dir);
        cfg.TestsProject = Abs(cfg.TestsProject, dir);
        cfg.Tests = Abs(cfg.Tests, dir);
        cfg.Json = Abs(cfg.Json, dir);
        cfg.Html = Abs(cfg.Html, dir);
        loadedFrom = path;
        return cfg;
    }

    static MutationConfig LoadJson(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<MutationConfig>(File.ReadAllText(path), Options) ?? new MutationConfig();
        }
        catch (JsonException e)
        {
            Console.Error.WriteLine($"invalid config {path}: {e.Message}");
            Environment.Exit(1);
            throw; // unreachable
        }
    }

    /// <summary>The legacy JSON deserialized verbatim — paths left relative — for init's
    /// migration to config.toml. Null when the file is malformed (init then writes a
    /// fresh starter instead of failing setup over a broken old file).</summary>
    internal static MutationConfig? TryLoadLegacyRaw(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<MutationConfig>(File.ReadAllText(path), Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static MutationConfig LoadToml(string path, TextWriter diag)
    {
        // Into the generic TomlTable (string/long/bool/TomlTable values), then mapped by
        // hand: the key set is small, unknown keys warn instead of silently doing nothing
        // (or failing on a config written for a newer mutato), and type mismatches name
        // the key.
        TomlTable table;
        try
        {
            // Null-coalesced: the deserializer is annotated nullable even though an
            // empty/comment-only file comes back as an empty table.
            table = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(path)) ?? new TomlTable();
        }
        catch (TomlException e)
        {
            Console.Error.WriteLine($"invalid config {path}: {e.Message}");
            Environment.Exit(1);
            throw; // unreachable
        }

        var cfg = new MutationConfig();
        foreach (var (key, value) in table)
        {
            switch (key)
            {
                case "project": cfg.Project = Str(path, key, value); break;
                case "tests": cfg.Tests = Str(path, key, value); break;
                case "tests-project": cfg.TestsProject = Str(path, key, value); break;
                case "tf": cfg.Tf = Str(path, key, value); break;
                case "configuration": cfg.Configuration = Str(path, key, value); break;
                case "filter": cfg.Filter = Str(path, key, value); break;
                case "files": cfg.Files = Str(path, key, value); break;
                case "since": cfg.Since = Str(path, key, value); break;
                case "test-class": cfg.TestClass = Str(path, key, value); break;
                case "host": cfg.Host = Str(path, key, value); break;
                case "json": cfg.Json = Str(path, key, value); break;
                case "html": cfg.Html = Str(path, key, value); break;
                case "workers": cfg.Workers = Int(path, key, value); break;
                case "timeout": cfg.Timeout = Int(path, key, value); break;
                case "audit": cfg.Audit = Int(path, key, value); break;
                case "recheck": cfg.Recheck = Bool(path, key, value); break;
                case "numeric-literals": cfg.NumericLiterals = Bool(path, key, value); break;
                case "data-detail": cfg.DataDetail = Bool(path, key, value); break;
                case GatedOperators.CollectionLiterals: cfg.CollectionLiterals = Bool(path, key, value); break;
                case GatedOperators.PatternConstants: cfg.PatternConstants = Bool(path, key, value); break;
                case GatedOperators.ForceConditionals: cfg.ForceConditionals = Bool(path, key, value); break;
                case GatedOperators.OptionDefaults: cfg.OptionDefaults = Bool(path, key, value); break;
                case GatedOperators.BlankPredicates: cfg.BlankPredicates = Bool(path, key, value); break;
                case GatedOperators.GuardRemoval: cfg.GuardRemoval = Bool(path, key, value); break;
                case GatedOperators.AssignmentRemoval: cfg.AssignmentRemoval = Bool(path, key, value); break;
                case "include-generated": cfg.IncludeGenerated = Bool(path, key, value); break;
                case "shared-output": cfg.SharedOutput = Bool(path, key, value); break;
                case "thresholds" when value is TomlTable t:
                    cfg.Thresholds = new ThresholdConfig();
                    foreach (var (tk, tv) in t)
                    {
                        switch (tk)
                        {
                            case "high": cfg.Thresholds.High = Int(path, "thresholds.high", tv); break;
                            case "break": cfg.Thresholds.Break = Int(path, "thresholds.break", tv); break;
                            default: WarnUnknown(diag, path, $"thresholds.{tk}"); break;
                        }
                    }
                    break;
                case "thresholds":
                    Fail(path, "'thresholds' must be a table ([thresholds] with high/break)");
                    break;
                default:
                    WarnUnknown(diag, path, key);
                    break;
            }
        }
        return cfg;
    }

    static void WarnUnknown(TextWriter diag, string path, string key) =>
        diag.WriteLine($"warning: {path}: unknown key '{key}' ignored (keys mirror the CLI flag names — see `mutato --help`)");

    static string Str(string path, string key, object v) =>
        v as string ?? Fail<string>(path, $"'{key}' must be a string");

    // Tomlyn hands back every integer as a long; a bare cast would wrap silently
    // (workers = 4294967300 landing as 4), so out-of-range says so instead.
    static int Int(string path, string key, object v) => v switch
    {
        long l when l >= int.MinValue && l <= int.MaxValue => (int)l,
        long l => Fail<int>(path, $"'{key}' is out of range ({l} does not fit in a 32-bit integer)"),
        _ => Fail<int>(path, $"'{key}' must be an integer"),
    };

    static bool Bool(string path, string key, object v) =>
        v is bool b ? b : Fail<bool>(path, $"'{key}' must be true or false");

    static void Fail(string path, string why) => Fail<int>(path, why);

    static T Fail<T>(string path, string why)
    {
        Console.Error.WriteLine($"invalid config {path}: {why}");
        Environment.Exit(1);
        throw new InvalidOperationException(); // unreachable
    }

    static string? Abs(string? p, string dir) => string.IsNullOrEmpty(p) ? null : Path.GetFullPath(Path.Combine(dir, p));
}
