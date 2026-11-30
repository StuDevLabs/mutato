using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mutato;

/// <summary>Which compiler front-end instruments a target: csc-mutato (C#) or fsc-mutato
/// (F#). Each honours a declared subset of the request fields; the CLI warns up front about
/// a set field the target's front-end ignores (<see cref="InstrumentationRequest.UnhonouredBy"/>)
/// instead of reporting a clean run that silently did nothing with it.</summary>
internal enum InstrumentationFrontEnd
{
    Csc,
    Fsc
}

/// <summary>One target of a run that names its targets in a list (ADR 0002): the compile whose output file is
/// <paramref name="Assembly"/> (its TargetFileName) is instrumented for <paramref name="Framework"/> (a
/// TargetFrameworkMoniker; empty = any) and writes <paramref name="CatalogPath"/>. <paramref name="Project"/> says which
/// project it is, for a reader of the file; a compile is matched on its output file name, which a run keeps unique among
/// its targets, as <see cref="InstrumentationRequest.OnlyAssembly"/> always has been.</summary>
internal sealed record InstrumentationTarget(string Project, string Assembly, string Framework, string CatalogPath);

/// <summary>
/// The whole payload the CLI hands a compiler front-end. One definition, one writer:
/// <see cref="ToEnvironment"/> is the only place the MUTATO_* instrumentation keys are
/// written, <see cref="FromEnvironment"/> is how the C# wrapper reads them back (the F#
/// mirror is <c>InstrumentationRequest</c> in fsc-mutato's Program.fs, pinned against this
/// one by FscRewriter.Tests), and the request's instrument-cache contribution
/// (<see cref="CacheKey"/>) is derived from the same fields — so the env block, the
/// wrapper's view and the cache stamp cannot drift apart.
///
/// The keys are internal to the CLI↔wrapper pair, which ship together — not a user-facing
/// contract. This file is source-linked into Mutato.Cli AND Mutato.CscWrapper (the same
/// trick Rewriter.Tests uses for the rewrite core): the wrapper is a standalone exe with no
/// shared assembly, so one source file IS the shared definition.
/// </summary>
internal sealed record InstrumentationRequest
{
    public const string CatalogKey = "MUTATO_CATALOG";
    public const string OnlyKey = "MUTATO_ONLY";
    public const string OnlyTfKey = "MUTATO_ONLY_TF";
    public const string FilterKey = "MUTATO_FILTER";
    public const string FilesKey = "MUTATO_FILES";
    public const string SinceFilesKey = "MUTATO_SINCE_FILES";
    public const string NumericKey = "MUTATO_NUMERIC";
    public const string DataDetailKey = "MUTATO_DATA_DETAIL";
    public const string GatedKey = "MUTATO_GATED";
    public const string IncludeGeneratedKey = "MUTATO_INCLUDE_GENERATED";
    public const string IgnoreMethodsKey = "MUTATO_IGNORE_METHODS";
    public const string NoAwaitGuardKey = "MUTATO_NO_AWAIT_GUARD";
    public const string NoOptimizeKey = "MUTATO_NO_OPTIMIZE";
    public const string TargetsKey = "MUTATO_TARGETS";

    // ignore-methods travels as one value: `|` can't appear in a method name or a glob.
    const char IgnoreMethodsSeparator = '|';

    /// <summary>Where the wrapper writes the mutant catalog. Empty = the wrapper's own
    /// fallback beside the compiler output (a bare wrapper invocation without the CLI).</summary>
    public required string CatalogPath
    {
        get; init;
    }

    /// <summary>The TargetFileName whose compilation gets mutated; every other compilation
    /// in the graph passes through untouched (MSBuild flows the wrapper to project
    /// references too). Empty = mutate whatever compiles (harness/standalone use).</summary>
    public required string OnlyAssembly
    {
        get; init;
    }

    /// <summary>The framework whose compile of <see cref="OnlyAssembly"/> gets mutated, as a
    /// TargetFrameworkMoniker (<c>.NETCoreApp,Version=v10.0</c>), the value the wrapper reads back off each
    /// compile's TargetFrameworkAttribute (<c>TargetCompiles.FrameworkOf</c>). A test project can reach a
    /// multi-targeted target a second time through another reference (a netstandard2.0 source generator or test
    /// helper), and that compile used to write the same catalog: the report then read the other framework's
    /// mutant ids (#605). A compile for another framework passes through. Empty = any framework.</summary>
    public string OnlyTargetFramework
    {
        get; init;
    } = "";

    /// <summary>--filter: comma-separated declaring-type prefixes; null = everything.</summary>
    public string? TypeFilter
    {
        get; init;
    }

    /// <summary>--files: comma-separated file globs; null = every user source.</summary>
    public string? FileGlobs
    {
        get; init;
    }

    /// <summary>--since: the changed-file SET (canonical absolute paths). Null = no since
    /// scope. The set — not the list file it travels in — is the field, so the env payload,
    /// the wrapper's intersect and the cache digest all derive from one value.</summary>
    public IReadOnlyList<string>? SinceFiles
    {
        get; init;
    }

    /// <summary>--numeric-literals: also mutate numeric literals.</summary>
    public bool NumericLiterals
    {
        get; init;
    }

    /// <summary>--data-detail: per-element mutants of large static data tables.</summary>
    public bool DataDetail
    {
        get; init;
    }

    /// <summary>The gated operators that are ON (#191). One field for the whole set: the
    /// CLI spells them separately, they travel together as one CSV.</summary>
    public IReadOnlySet<GatedOperator> Gated
    {
        get; init;
    } = new HashSet<GatedOperator>();

    /// <summary>--include-generated: also mutate generated files.</summary>
    public bool IncludeGenerated
    {
        get; init;
    }

    /// <summary>ignore-methods (#466): Stryker-style method globs whose calls get no
    /// mutants. Empty = none. C# only.</summary>
    public IReadOnlyList<string> IgnoreMethods
    {
        get; init;
    } = [];

    /// <summary>The await guard (#540): every wait on a task in target code goes through
    /// <c>MutantContext.Guard</c>, so a mutant that leaves a task forever incomplete unwinds
    /// in-process when its deadline fires instead of being hard-killed. On by default;
    /// --no-await-guard (or config <c>await-guard: false</c>) turns it off. It adds no mutant,
    /// but it changes the woven code, so it is in the stamp. C# only: fsc-mutato weaves no
    /// guard, so off is what it already does.</summary>
    public bool AwaitGuard
    {
        get; init;
    } = true;

    /// <summary>Compile the instrumented target with optimizations (<c>/optimize+</c>), keeping its configuration's
    /// defines. Debug code runs every IsActive/Hit call and the target's own code unoptimized: Markdig's test bodies took
    /// ~1.8 ms a test instrumented against 0.18 ms plain, and an optimized assembly is also one precompile takes.
    /// Only the compiles the wrapper instruments change; the tests' own assemblies stay as built. It changes the
    /// woven assembly, so it is in the stamp. On by default; --no-optimize (or config <c>optimize: false</c>) turns it
    /// off. C# only: an F# target builds as its configuration says, which is what off does, so it isn't reported as
    /// unhonoured.</summary>
    public bool Optimize
    {
        get; init;
    } = true;

    /// <summary>The run's targets, when it names them in a list (ADR 0002): each compile looks itself up in it
    /// (<see cref="ForCompile"/>), and one that isn't there passes through. It replaces <see cref="OnlyAssembly"/>,
    /// <see cref="OnlyTargetFramework"/> and <see cref="CatalogPath"/>, which a request with a list leaves empty: they
    /// are each target's own. Travels as a file (<see cref="TargetsKey"/>), since paths and framework monikers carry
    /// every separator a single value could use. Null = the single-target keys.</summary>
    public IReadOnlyList<InstrumentationTarget>? Targets
    {
        get; init;
    }

    /// <summary>The request one compile acts on: the request itself without a target list; with one, the entry for
    /// <paramref name="outputFileName"/> in the single-target keys, or null when it names no such target and the
    /// compile passes through.</summary>
    public InstrumentationRequest? ForCompile(string? outputFileName)
    {
        if (Targets is null)
        {
            return this;
        }

        return Targets.FirstOrDefault(
            t => string.Equals(t.Assembly, outputFileName, StringComparison.OrdinalIgnoreCase))
            is { } target
            ? ForTarget(target)
            : null;
    }

    /// <summary>This request with <paramref name="target"/> in the single-target keys and no list: what its compile
    /// reads, and what its instrument cache is stamped with, so a target stamps the same whether it is a run's only
    /// target or one of several.</summary>
    public InstrumentationRequest ForTarget(InstrumentationTarget target) => this with
    {
        Targets = null,
        OnlyAssembly = target.Assembly,
        OnlyTargetFramework = target.Framework,
        CatalogPath = target.CatalogPath,
    };

    /// <summary>The env payload — the ONLY place these keys are written. A "1" flag is set
    /// only when on and a string only when non-empty, so an unset knob reads as absent on
    /// the wrapper side exactly as it always has. The since set is materialized here as an
    /// exact-path list file (not an env value — a big PR's list can outgrow one; not globs
    /// — suffix matching would over-match same-named files elsewhere), see
    /// <see cref="WriteSinceList"/>.</summary>
    public Dictionary<string, string> ToEnvironment()
    {
        var env = new Dictionary<string, string>();
        if (CatalogPath.Length > 0)
        {
            env[CatalogKey] = CatalogPath;
        }

        if (Targets is { } targets)
        {
            env[TargetsKey] = WriteTargets(targets);
        }

        if (OnlyAssembly.Length > 0)
        {
            env[OnlyKey] = OnlyAssembly;
        }

        if (OnlyTargetFramework.Length > 0)
        {
            env[OnlyTfKey] = OnlyTargetFramework;
        }

        if (TypeFilter is not null)
        {
            env[FilterKey] = TypeFilter;
        }

        if (FileGlobs is not null)
        {
            env[FilesKey] = FileGlobs;
        }

        if (SinceFiles is { } sinceFiles)
        {
            env[SinceFilesKey] = WriteSinceList(sinceFiles);
        }

        if (NumericLiterals)
        {
            env[NumericKey] = "1";
        }

        if (DataDetail)
        {
            env[DataDetailKey] = "1";
        }

        if (Gated.Count > 0)
        {
            env[GatedKey] = GatedOperators.Csv(Gated);
        }

        if (IncludeGenerated)
        {
            env[IncludeGeneratedKey] = "1";
        }

        if (IgnoreMethods.Count > 0)
        {
            env[IgnoreMethodsKey] = string.Join(IgnoreMethodsSeparator, IgnoreMethods);
        }

        // Default-on, so the keys carry the opt-outs: a bare wrapper invocation guards and optimizes too.
        if (!AwaitGuard)
        {
            env[NoAwaitGuardKey] = "1";
        }

        if (!Optimize)
        {
            env[NoOptimizeKey] = "1";
        }

        return env;
    }

    /// <summary>Where the since list travels: the <c>.since</c> sidecar beside the catalog
    /// (the convention <c>.generated</c> already uses), so a run overwrites its own list in
    /// place in obj/mutato instead of leaving one more file in the temp dir every run — the
    /// build reads it whenever it likes (MSBuild flows the wrapper to project references,
    /// so more than one compile can read it) and the next run replaces it. A catalog path
    /// that can't take the sidecar — a bare wrapper invocation with no catalog, an
    /// unwritable or malformed directory — falls back to a temp file: where the list lives
    /// is never a reason to fail a build.</summary>
    string WriteSinceList(IReadOnlyList<string> files) => WriteSidecar(
        ".since",
        path => File.WriteAllLines(path, files));

    /// <summary>The target list as JSON, beside the first target's catalog as the since list is (<c>.targets</c>), read
    /// back before the build starts. A compile the list doesn't name passes through, so a list the wrappers couldn't
    /// read would build every target plain and record nothing; the CLI reading it back as written is what lets it be
    /// sure they can.</summary>
    string WriteTargets(IReadOnlyList<InstrumentationTarget> targets)
    {
        var path = WriteTargetsFile(targets);
        if (!ReadTargets(path).SequenceEqual(targets))
        {
            throw new IOException($"the build's target list ({path}) did not read back as written");
        }
        return path;
    }

    string WriteTargetsFile(IReadOnlyList<InstrumentationTarget> targets) => WriteSidecar(".targets", path =>
    {
        using var stream = File.Create(path);
        using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        json.WriteStartObject();
        json.WriteStartArray("targets");
        foreach (var t in targets)
        {
            json.WriteStartObject();
            json.WriteString("project", t.Project);
            json.WriteString("assembly", t.Assembly);
            json.WriteString("framework", t.Framework);
            json.WriteString("catalog", t.CatalogPath);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
    });

    /// <summary>Reads a target list <see cref="WriteTargets"/> wrote. Unreadable or malformed reads as an empty list, so
    /// every compile passes through and the CLI, finding no catalog, says so: the fail-open stance every wrapper path
    /// takes.</summary>
    public static IReadOnlyList<InstrumentationTarget> ReadTargets(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.GetProperty("targets").EnumerateArray()
                .Select(t => new InstrumentationTarget(
                    t.GetProperty("project").GetString() ?? "",
                    t.GetProperty("assembly").GetString() ?? "",
                    t.GetProperty("framework").GetString() ?? "",
                    t.GetProperty("catalog").GetString() ?? ""))
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or KeyNotFoundException or InvalidOperationException)
        {
            return [];
        }
    }

    // Beside the catalog (the first target's, for a list), so a run overwrites its own file in place in obj/mutato; a
    // temp file when there's no catalog to sit beside or it can't be written there.
    string WriteSidecar(string extension, Action<string> write)
    {
        var anchor = CatalogPath.Length > 0 ? CatalogPath : Targets?.FirstOrDefault()?.CatalogPath ?? "";
        if (anchor.Length > 0)
        {
            try
            {
                var sidecar = Path.GetFullPath(anchor) + extension;
                Directory.CreateDirectory(Path.GetDirectoryName(sidecar)!);
                write(sidecar);
                return sidecar;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException) { }
        }

        var temp = Path.GetTempFileName();
        write(temp);
        return temp;
    }

    /// <summary>Read the request back from the wrapper's environment (pass any lookup for
    /// tests). The since list file is loaded here, so consumers see the SET, not the path;
    /// a missing/unreadable list file reads as "no since scope" — the fail-open stance every
    /// wrapper path takes.</summary>
    public static InstrumentationRequest FromEnvironment(Func<string, string?> env)
    {
        IReadOnlyList<string>? sinceFiles = null;
        if (env(SinceFilesKey) is { Length: > 0 } sinceList && File.Exists(sinceList))
        {
            try
            {
                sinceFiles = File.ReadLines(sinceList).Where(l => l.Length > 0).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Fail open: an unreadable list (locked, permissions) = no since scope. A
                // wrapper that can't read the list must still compile the target.
            }
        }

        return new InstrumentationRequest
        {
            CatalogPath = env(CatalogKey) ?? "",
            OnlyAssembly = env(OnlyKey) ?? "",
            OnlyTargetFramework = env(OnlyTfKey) ?? "",
            TypeFilter = NonEmpty(env(FilterKey)),
            FileGlobs = NonEmpty(env(FilesKey)),
            SinceFiles = sinceFiles,
            NumericLiterals = env(NumericKey) == "1",
            DataDetail = env(DataDetailKey) == "1",
            Gated = GatedOperators.Parse(env(GatedKey)),
            IncludeGenerated = env(IncludeGeneratedKey) == "1",
            IgnoreMethods = (env(IgnoreMethodsKey) ?? "").Split(
                IgnoreMethodsSeparator,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            AwaitGuard = env(NoAwaitGuardKey) != "1",
            Optimize = env(NoOptimizeKey) != "1",
            Targets = env(TargetsKey) is { Length: > 0 } targets ? ReadTargets(targets) : null,
        };
    }

    static string? NonEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    /// <summary>This request's contribution to the instrument-cache stamp (see
    /// BuildTooling.CreateCache): one line per mutant-set-shaping or weave-shaping field, derived from the
    /// same properties <see cref="ToEnvironment"/> writes, so a knob added to the env
    /// cannot silently miss the stamp. CatalogPath is deliberately absent — it is where
    /// output lands, not an input that shapes the mutant set. The since line digests the
    /// file SET (order-independent), never the list file it travels in.</summary>
    public string CacheKey() => string.Join("\n",
        $"only: {OnlyAssembly} {OnlyTargetFramework}",
        $"filter: {TypeFilter}",
        $"files: {FileGlobs}",
        $"since: {SinceDigest()}",
        $"ignore-methods: {string.Join(IgnoreMethodsSeparator, IgnoreMethods)}",
        $"flags: numeric={NumericLiterals} data={DataDetail} gated={GatedOperators.Csv(Gated)} generated={IncludeGenerated} await-guard={AwaitGuard} optimize={Optimize}");

    string SinceDigest()
    {
        if (SinceFiles is null)
        {
            return "";
        }

        var joined = string.Join("\n", SinceFiles.Order(StringComparer.Ordinal));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(joined)));
        return $"{SinceFiles.Count} files {hash[..16]}";
    }

    /// <summary>Which front-end instruments this target — the same test MSBuild's toolset
    /// redirection makes, keyed on the project extension.</summary>
    public static InstrumentationFrontEnd FrontEndFor(string projectPath) =>
        projectPath.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
            ? InstrumentationFrontEnd.Fsc
            : InstrumentationFrontEnd.Csc;

    /// <summary>The user-facing flags set on this request that <paramref name="frontEnd"/>
    /// cannot act on — measured against each wrapper's source (which keys it reads), not
    /// inferred. The CLI turns these into up-front warnings: a flag the wrapper ignores must
    /// say so, not report success (docs/REALWORLD-FANTOMAS.md: --files printed 883 mutants
    /// in a file fsc-mutato never scoped to — the wrapper honours it since #230).
    ///
    /// SinceFiles is deliberately not reported for fsc: the wrapper ignores
    /// MUTATO_SINCE_FILES, but the CLI re-filters the catalog line-level after
    /// instrumentation (Orchestrator), so --since on F# is wasted instrumentation work,
    /// not a wrong answer.</summary>
    public IReadOnlyList<string> UnhonouredBy(InstrumentationFrontEnd frontEnd)
    {
        var flags = new List<string>();
        if (frontEnd == InstrumentationFrontEnd.Fsc)
        {
            if (NumericLiterals)
            {
                flags.Add("--numeric-literals");
            }

            if (DataDetail)
            {
                flags.Add("--data-detail");
            }

            if (IncludeGenerated)
            {
                flags.Add("--include-generated");
            }

            if (IgnoreMethods.Count > 0)
            {
                flags.Add("ignore-methods");
            }
        }
        // Each gated row names the front-ends that act on it (GatedOperators.HonouredBy);
        // set on any other target it buys nothing. Asked
        // per-operator rather than "csc honours no gated row", which was true only while
        // every row was F#-only (--guard-removal, #357, is the first csc one).
        flags.AddRange(GatedOperators.All
            .Where(op => Gated.Contains(op) && !GatedOperators.HonouredBy(op, frontEnd))
            .Select(op => "--" + GatedOperators.Name(op)));

        return flags;
    }
}
