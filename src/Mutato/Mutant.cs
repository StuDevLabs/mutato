namespace Mutato;

public enum MutantStatus
{
    Pending,
    Killed,
    Survived,
    NoCoverage,
    Timeout,
    CompileError
}

/// <summary>Exact source location + text for a mutant (the rewritten node's span).</summary>
public sealed record SourceInfo(
    string File, int StartLine, int StartColumn, int EndLine, int EndColumn, string LineText)
{
    public string Where => $"{System.IO.Path.GetFileName(File)}:{StartLine}:{StartColumn}";
    /// <summary>The source text covered by the span (single line only).</summary>
    public string SpanText =>
        StartLine == EndLine && StartColumn >= 1 && EndColumn <= LineText.Length + 1
            ? LineText[(StartColumn - 1)..(EndColumn - 1)]
            : LineText.Trim();
}

/// <summary>
/// A single discovered mutation, as a transport POCO. The csc-wrapper front-end
/// rewrites the source (where the mutant id is baked into the instrumented
/// assembly's schemata) and emits these for coverage, verdicts and reporting.
/// Identity is the (declaring type, method) the mutation lives in; the precise
/// mutation point is already encoded in the instrumented assembly via the id.
/// Deliberately verdict-free: what a run decided about a mutant lives in the
/// <see cref="VerdictLedger"/>, keyed by <see cref="Id"/> — this type is the
/// immutable identity those verdicts point at.
/// </summary>
public sealed class Mutant
{
    public required int Id
    {
        get; init;
    }
    public required string DeclaringType
    {
        get; init;
    }
    public required string MethodName
    {
        get; init;
    }
    public required string Operator
    {
        get; init;
    } // e.g. "Arithmetic"
    public required string Symbol
    {
        get; init;
    } // e.g. "+  ->  -"

    /// <summary>
    /// The exact source text that replaces <see cref="Source"/>'s span when this
    /// mutant is active ("" = statement removed). Emitted by the rewriter from the
    /// original operands, so diffs are exact — no reconstruction heuristics.
    /// </summary>
    public string? Replacement
    {
        get; init;
    }

    /// <summary>
    /// A per-element mutant of a large static data table (emitted only under --data-detail).
    /// Run like any other mutant, but scored as "data coverage" — excluded from the mutation
    /// score denominator and the survivors/test-gap list. See docs/DATA-TABLE-MUTANTS.md.
    /// </summary>
    public bool IsData
    {
        get; init;
    }

    /// <summary>
    /// The mutant sits in a function that only static initializers reach, so, like a
    /// <c>.cctor</c> body, it runs once per process before any warm mutant is active.
    /// Routed to the cold phase with the <c>.cctor</c> mutants.
    /// </summary>
    public bool IsStaticInit
    {
        get; init;
    }

    /// <summary>
    /// A hash of the code of the member the mutant sits in, from the rewriter: a method, constructor, property or
    /// field with the lambdas and local functions inside it. The run history reuses a verdict only while it is
    /// unchanged (<c>RunHistory.Covering</c>). Null from a front-end that doesn't compute one.
    /// </summary>
    public string? MemberHash
    {
        get; init;
    }

    /// <summary>Whether a warm lane cannot execute this mutant, so only a cold one-shot can judge it.</summary>
    public bool RunsOncePerProcess => MethodName == ".cctor" || IsStaticInit;

    /// <summary>Source location + text (always present for source-rewritten mutants).</summary>
    public SourceInfo? Source
    {
        get; set;
    }

    public string Location => Source?.Where ?? $"{DeclaringType}.{MethodName}";
    public override string ToString() => $"#{Id} {Location}  {Operator}: {Symbol}";
}
