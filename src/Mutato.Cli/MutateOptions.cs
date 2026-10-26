namespace Mutato.Cli;

// The raw, as-parsed CLI values for a mutate run. Nullable throughout so "unset" stays
// distinguishable from "set to the default" — the orchestrator merges these with the
// config file (CLI always wins) and applies defaults.
public sealed record MutateOptions(
    string? Config,
    string? Project,
    string? Tests,
    string? TestsProject,
    string? Tf,
    string? Configuration,
    string? Target,
    string? Filter,
    string? Files,
    string? Since,
    string? TestClass,
    string? Host,
    int? Workers,
    int? Timeout,
    int? Audit,
    bool Recheck,
    bool NumericLiterals,
    bool DataDetail,
    bool CollectionLiterals,
    bool PatternConstants,
    bool ForceConditionals,
    bool OptionDefaults,
    bool BlankPredicates,
    bool GuardRemoval,
    bool AssignmentRemoval,
    bool IncludeGenerated,
    bool Plain,
    bool BaselineOnly,
    string? Json,
    string? Html,
    bool NoHtml,
    string? Wrapper,
    bool SharedOutput);
