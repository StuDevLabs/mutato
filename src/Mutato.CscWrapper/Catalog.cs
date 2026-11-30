// Rich catalog record — carries everything the mutato CLI's Mutant POCO needs
// (declaring type, method incl. ".cctor" routing, operator category, source span).
// Replacement is the EXACT source text that replaces the node span ("" = removed) —
// derived from the ORIGINAL operands, so nested schemata never leak into diffs.
record Mutant(
    int Id, string DeclaringType, string MethodName, string Category, string Symbol, string Replacement,
    string File, int StartLine, int StartColumn, int EndLine, int EndColumn, string LineText,
    // True for the per-element mutants of a large static data table (emitted only under
    // --data-detail): they are RUN but scored as "data coverage", not test adequacy —
    // see docs/DATA-TABLE-MUTANTS.md. The table's one collapse HOM has Data == false.
    bool Data = false,
    // True when the mutant sits in a function that only static initializers reach
    // (StaticInitReach): it runs once per process, like a .cctor body, so it is routed cold.
    bool StaticInit = false,
    // A hash of the code of the member the mutant sits in (see SchemataRewriter.MemberHash): the run history
    // reuses a verdict only while it is unchanged.
    string? Member = null,
    // A recurring shape the reports group survivors by (Mutato.MutantIdioms, #575): "fluent-return" for a Return
    // mutant of `return this` or of an extension method returning its receiver. Null otherwise.
    string? Idiom = null,
    // True when the mutant sits in a lazy initialization of a static field (LazyStaticInit, #569): only the first
    // evaluation decides anything, and a warm worker has made it before the mutant is active, so it is routed cold.
    bool LazyInit = false);
