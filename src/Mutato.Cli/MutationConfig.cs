using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mutato.Cli;

// A small, forward-compatible config file (`mutation-config.json`). Every field is
// nullable so "unset" is distinguishable from "set to the default" — CLI flags always
// win over the file. Relative project/output paths are resolved against the config
// file's own directory (so a config can live next to the solution and be run from
// anywhere).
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

    public const string DefaultFileName = "mutation-config.json";

    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // Load config from `explicitPath` (--config), else `./mutation-config.json` if present.
    // Missing default file → empty config (zero-config is valid). Missing explicit file or
    // malformed JSON → hard error (the user asked for a config that isn't usable).
    public static MutationConfig Load(string? explicitPath, string baseDir, out string? loadedFrom)
    {
        loadedFrom = null;
        var path = explicitPath is not null
            ? Path.GetFullPath(explicitPath)
            : Path.Combine(baseDir, DefaultFileName);
        if (!File.Exists(path))
        {
            if (explicitPath is not null)
            {
                Console.Error.WriteLine($"config not found: {path}");
                Environment.Exit(1);
            }
            return new MutationConfig();
        }
        MutationConfig cfg;
        try
        {
            cfg = JsonSerializer.Deserialize<MutationConfig>(File.ReadAllText(path), Options) ?? new MutationConfig();
        }
        catch (JsonException e)
        {
            Console.Error.WriteLine($"invalid config {path}: {e.Message}");
            Environment.Exit(1);
            throw; // unreachable
        }
        var dir = Path.GetDirectoryName(path)!;
        cfg.Project = Abs(cfg.Project, dir);
        cfg.TestsProject = Abs(cfg.TestsProject, dir);
        cfg.Tests = Abs(cfg.Tests, dir);
        cfg.Json = Abs(cfg.Json, dir);
        cfg.Html = Abs(cfg.Html, dir);
        loadedFrom = path;
        return cfg;
    }

    static string? Abs(string? p, string dir) => string.IsNullOrEmpty(p) ? null : Path.GetFullPath(Path.Combine(dir, p));
}
