using Mutato.Cli.Build;
using Mutato.Cli.Coverage;
using Mutato.Cli.Presentation;
using Mutato.Cli.Scope;

namespace Mutato.Cli.Setup;

/// <summary>Everything a run needs, resolved once up front: CLI flags merged over
/// config-file values (CLI always wins), paths canonicalized, defaults applied.
/// Host is null when unset or "auto" — the worker then auto-detects.</summary>
/// <param name="Project">The first of <see cref="Projects"/>: the run's only target, or the one whose directory
/// anchors what needs one place (the build's working directory, --since).</param>
/// <param name="Projects">The run's targets, sorted by path, so their order and ids don't move between runs
/// (ADR 0002).</param>
/// <param name="HistoryPaths">Each target's run history file, beside <see cref="Projects"/>; null under
/// --no-history.</param>
/// <param name="TestsProject">The suite this plan builds and runs: the run's only one, or, in a suite's own plan
/// (<c>SuiteRun.Plan</c>), that suite.</param>
/// <param name="TestsProjects">The run's suites in config order, the order they are scored in (ADR 0002); null on
/// the two-step path (--tests).</param>
/// <param name="Reaches">With several suites, the targets each of <see cref="TestsProjects"/> reaches, in the run's
/// order (<see cref="Reach"/>); null with one, which tests every target.</param>
/// <param name="SuiteTargets">In a suite's own plan, the targets its build instruments: those it reaches. Null for
/// every one of <see cref="Projects"/>.</param>
internal sealed partial record RunPlan(
    MutationConfig Config,
    BuildTooling Bt,
    string Project,
    IReadOnlyList<string> Projects,
    IReadOnlyList<string>? HistoryPaths,
    string? Tests,
    string? TestsProject,
    IReadOnlyList<string>? TestsProjects,
    IReadOnlyList<IReadOnlyList<string>>? Reaches,
    IReadOnlyList<string>? SuiteTargets,
    string? Tf,
    string? Filter,
    string? Files,
    /// <summary>Source-file globs never mutated (--exclude-files): not part of the scope, so a run with only these is
    /// still unscoped.</summary>
    string? ExcludeFiles,
    string? Since,
    GitScope? SinceScope,
    /// <summary>The test classes the run uses; null for all of them.</summary>
    TestSelection? Selection,
    string? Host,
    int Workers,
    /// <summary>-w or the config key set <see cref="Workers"/>, so the lane count isn't sized from the suite.</summary>
    bool WorkersSet,
    int ColdSlots,
    int TimeoutSec,
    int AuditPercent,
    RecheckMode Recheck,
    bool NumericLiterals,
    bool DataDetail,
    /// <summary>The gated operators that are ON. One field for the whole set
    /// rather than one per row: the CLI spells them separately, they travel together
    /// (one MUTATO_GATED CSV on the wire), and the sixth row costs a table entry
    /// instead of a plumbing pass.</summary>
    IReadOnlySet<GatedOperator> Gated,
    bool IncludeGenerated,
    bool Plain,
    bool BaselineOnly,
    string? Json,
    string? Sarif,
    string? Html,
    bool NoHtml,
    /// <summary>The CI gate: --threshold-break, else thresholds.break. Null = no gate.</summary>
    int? ThresholdBreak,
    /// <summary>The first target's run history file, or null under --no-history.</summary>
    string? HistoryPath,
    /// <summary>What the run takes from the history besides which test runs first (<see cref="ReuseMode"/>).</summary>
    ReuseMode Reuse,
    /// <summary>Weave the await guard: on unless --no-await-guard or config await-guard: false.</summary>
    bool AwaitGuard,
    /// <summary>Precompile the suite before the run (<see cref="Build.Precompile"/>): on unless --no-precompile or
    /// config precompile: false, and never in a folder mutato didn't build into (--tests, --shared-output).</summary>
    bool Precompile,
    /// <summary>Compile the instrumented C# projects with /optimize+ (<see cref="InstrumentationRequest.Optimize"/>):
    /// on unless --no-optimize or config optimize: false. It is part of each C# target's history setup.</summary>
    bool Optimize,
    /// <summary>Discovery found the suites; the user named none. A run of several leaves out one that doesn't
    /// build or that no host can run, where a named one stops the run.</summary>
    bool SuitesFound = false,
    /// <summary>Discovery found the targets too, so one left with no suite is left out with it.</summary>
    bool TargetsFound = false,
    /// <summary>With several suites, the TFM each builds for where it lists it: the newest they all list, so
    /// they load one build of each target. Null: each builds for its own newest.</summary>
    string? TestsTf = null)
{
    /// <summary>The run's clock: every reading, wait and timer of the run goes through it.</summary>
    public required TimeProvider Time
    {
        get; init;
    }

    /// <summary>The instrumentation payload for the target — the ONE place it is
    /// assembled. BuildTooling.CreateCache and ToEnvironment consume the same
    /// object, so the env block and the cache stamp cannot diverge. CatalogPath starts
    /// empty and is filled in from the instrument cache by the build path.</summary>
    public InstrumentationRequest Request(string onlyAssembly, string onlyTargetFramework = "") => new()
    {
        CatalogPath = "",
        OnlyAssembly = onlyAssembly,
        OnlyTargetFramework = onlyTargetFramework,
        TypeFilter = Filter,
        FileGlobs = FileSelector.Globs(Files),
        ExcludeFileGlobs = ExcludeFiles,
        SinceFiles = SinceScope?.ChangedFiles,
        NumericLiterals = NumericLiterals,
        DataDetail = DataDetail,
        Gated = Gated,
        IncludeGenerated = IncludeGenerated,
        IgnoreMethods = Config.IgnoreMethods ?? [],
        ExcludeOperators = Config.ExcludedCategories(),
        AwaitGuard = AwaitGuard,
        Optimize = Optimize,
    };

    /// <summary>One plan per suite, in the run's order (ADR 0002), each building the targets it reaches; a run's only
    /// suite runs the run's own.</summary>
    public List<RunPlan> SuitePlans() => TestsProjects is { Count: > 1 } several
        ? several.Select((t, k) => this with { TestsProject = t, SuiteTargets = Reaches![k] }).ToList()
        : [this];

    /// <summary>The run as <see cref="Remaining"/> leaves it: its suites, targets, their history files and reach.</summary>
    public RunPlan Keeping((IReadOnlyList<int> Suites, IReadOnlyList<int> Targets) kept)
    {
        var suites = kept.Suites.Select(k => TestsProjects![k]).ToList();
        var targets = kept.Targets.Select(i => Projects[i]).ToList();
        var history = HistoryPaths is { } paths ? kept.Targets.Select(i => paths[i]).ToList() : null;
        return this with
        {
            Project = targets[0],
            Projects = targets,
            HistoryPaths = history,
            HistoryPath = history?[0],
            TestsProject = suites[0],
            TestsProjects = suites,
            Reaches = suites.Count > 1 ? kept.Suites.Select(k => Reaches![k]).ToList() : null,
        };
    }

    /// <summary>The run scores part of the target's mutants: --filter, --files or --since.</summary>
    public bool ScopesMutants => Filter is not null || Files is not null || Since is not null;

    /// <summary>What the run mutates, in words: the --filter / --files / --since scope, or "all types".</summary>
    public string ScopeLabel()
    {
        var scopeLabel = (Filter, Files) switch
        {
            ({ } f, { } g) => $"{f} in {g}",
            ({ } f, null) => f,
            (null, { } g) => g,
            _ => "all types",
        };
        if (Since is { } sinceRef)
        {
            scopeLabel = Filter is null && Files is null
                ? $"changed since {sinceRef}"
                : $"{scopeLabel}, changed since {sinceRef}";
        }

        return scopeLabel;
    }

    public SetupIdentity Identity(string target, string targetTf, string tests, string testsTf) =>
        new(target, targetTf, tests, testsTf, ScopeLabel(), Workers, ColdSlots, HistoryPath is not null,
            Reuse == ReuseMode.Verdicts);
}

/// <summary>What a run takes from its history besides which test runs first. <see cref="Shortcuts"/> is the default:
/// every verdict is observed in the run that reports it, and the history only spares work that re-reads it (the
/// remembered second unmutated pass, a repeat kill read once). <see cref="Verdicts"/> (--reuse) also takes steady
/// survivors and repeated hangs without running them, or running only a survivor's new and changed tests; <see cref="None"/> (--no-reuse) takes neither.</summary>
internal enum ReuseMode
{
    None,
    Shortcuts,
    Verdicts,
}
