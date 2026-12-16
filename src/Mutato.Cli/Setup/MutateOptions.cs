namespace Mutato.Cli.Setup;

// The raw, as-parsed CLI values for a mutate run. Nullable throughout so "unset" stays
// distinguishable from "set to the default" — the orchestrator merges these with the
// config file (CLI always wins) and applies defaults.
internal sealed record MutateOptions(
    string? Config,
    /// <summary>The targets (--project, repeatable; ADR 0002); null when none was given.</summary>
    string[]? Project,
    string? Tests,
    /// <summary>The suites (--test-project, repeatable; ADR 0002), in the order given; null when none was given.
    /// </summary>
    string[]? TestProject,
    string? Tf,
    string? Configuration,
    string? Filter,
    string? Files,
    string? ExcludeFiles,
    string? Since,
    string? TestClass,
    string? ExcludeTestClass,
    string? Host,
    int? Workers,
    int? Timeout,
    int? Audit,
    bool Recheck,
    bool NoRecheck,
    bool NumericLiterals,
    bool DataDetail,
    IReadOnlySet<GatedOperator> Gated,
    bool IncludeGenerated,
    bool Plain,
    bool BaselineOnly,
    string? Json,
    string? Html,
    bool NoHtml,
    string? Wrapper,
    bool SharedOutput,
    int? ThresholdBreak,
    string? History = null,
    bool NoHistory = false,
    bool Reuse = false,
    bool NoReuse = false,
    bool NoAwaitGuard = false,
    bool NoPrecompile = false,
    bool NoOptimize = false,
    /// <summary>Open the run's window (--gui, docs/run-gui).</summary>
    bool Gui = false,
    /// <summary>Also write the window's feed to this file (--gui-feed, hidden), with or without the window.</summary>
    string? GuiFeed = null,
    /// <summary>Publish the report to a Stryker dashboard (--dashboard).</summary>
    bool Dashboard = false,
    string? DashboardUrl = null,
    string? DashboardProject = null,
    string? DashboardVersion = null,
    string? DashboardModule = null);
