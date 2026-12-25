namespace Mutato.Cli.Model;

internal enum MutantStatus
{
    Pending,
    Killed,
    Survived,
    NoCoverage,
    Timeout,
    CompileError
}

/// <summary>Exact source location + text for a mutant (the rewritten node's span).</summary>
internal sealed record SourceInfo(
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
/// <c>VerdictLedger</c>, keyed by <see cref="Id"/> — this type is the
/// immutable identity those verdicts point at.
/// </summary>
internal sealed class Mutant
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

    /// <summary>The member the mutant belongs to as a selector names it: a C# documentation id
    /// (<c>M:Ns.Type.Parse(System.String)</c>), or for F# the binding's name alone (<c>Ns.Module.parse</c>). A lambda
    /// counts as the member around it. Null when the code sits in no member, or the catalog predates it.</summary>
    public string? Owner
    {
        get; init;
    }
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
    /// The mutant sits in a lazy initialization of a static field (<c>F ??= …</c>, <c>if (F == null) F = …</c>).
    /// The check runs on every call, but only its first evaluation decides anything, and a warm worker has made that
    /// before the mutant is active. Routed to the cold phase with the <c>.cctor</c> mutants.
    /// </summary>
    public bool IsLazyInit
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

    /// <summary>
    /// A recurring shape the rewriter recognised at the mutation site (<see cref="MutantIdioms"/>), so the reports
    /// can group its survivors instead of listing each one: a class of fluent overloads yields one near-identical
    /// survivor per overload, a table written as calls a few per row. Null for an ordinary mutant. Never part of the score.
    /// </summary>
    public string? Idiom
    {
        get; init;
    }

    /// <summary>
    /// A disable comment took the mutant out (ADR 0004), with the reason the report gives. The build left it unwoven,
    /// so the run never schedules it: the reports list it as Ignored and the score leaves it out. Null for every
    /// mutant the run tests.
    /// </summary>
    public string? Disabled
    {
        get; init;
    }

    /// <summary>This mutant under another id: a target's catalog numbers its mutants from 1, and a run with several
    /// targets moves each target's ids up by its base (ADR 0002). Everything else is the same.</summary>
    public Mutant WithId(int id) => new()
    {
        Id = id,
        DeclaringType = DeclaringType,
        MethodName = MethodName,
        Operator = Operator,
        Owner = Owner,
        Symbol = Symbol,
        Replacement = Replacement,
        IsData = IsData,
        IsStaticInit = IsStaticInit,
        IsLazyInit = IsLazyInit,
        MemberHash = MemberHash,
        Idiom = Idiom,
        Disabled = Disabled,
        Source = Source,
    };

    /// <summary>Whether a warm lane cannot execute this mutant, so only a cold one-shot can judge it.</summary>
    public bool RunsOncePerProcess => MethodName == ".cctor" || IsStaticInit || IsLazyInit;

    /// <summary>Source location + text (always present for source-rewritten mutants).</summary>
    public SourceInfo? Source
    {
        get; set;
    }

    public string Location => Source?.Where ?? $"{DeclaringType}.{MethodName}";
    public override string ToString() => $"#{Id} {Location}  {Operator}: {Symbol}";
}

/// <summary>The values of <see cref="Mutant.Idiom"/>.</summary>
internal static class MutantIdioms
{
    /// <summary>A Return mutant of <c>return this</c>, or of an extension method returning its receiver
    /// (<c>return rule;</c>): a fluent overload handing back what it was called on. Each survives where no test
    /// chains a call after that overload, so a fluent API yields one per overload.</summary>
    public const string FluentReturn = "fluent-return";

    private const string RepeatedCallPrefix = "repeated-call:";

    /// <summary>
    /// The method a table calls once per row (<c>Map("URL", typeof(Uri)); Map("GEO", typeof(Location)); …</c>), or
    /// null for any other idiom. The value is <c>repeated-call:START:METHOD</c>, where START is the table's offset in the file, so
    /// two tables of one file stay apart.
    /// </summary>
    public static string? RepeatedCallee(string? idiom) =>
        idiom?.StartsWith(RepeatedCallPrefix, StringComparison.Ordinal) == true
            ? idiom[(idiom.IndexOf(':', RepeatedCallPrefix.Length) + 1)..]
            : null;

    /// <summary>The survivors the reports fold into one row: those of one idiom in one file, where there are at least
    /// two of them (one alone is just a row). With <paramref name="targetOf"/>, a file two targets compile counts once
    /// for each, as the HTML report lists it. report.js applies the same rule.</summary>
    public static IReadOnlyList<IGrouping<(string? Target, string File, string Idiom), Mutant>> Groups(
        IEnumerable<Mutant> survivors, Func<Mutant, string>? targetOf = null) =>
        [.. survivors
                .Where(m => m.Idiom is not null && m.Source is not null)
                .GroupBy(m => (targetOf?.Invoke(m), m.Source!.File, m.Idiom!))
                .Where(g => g.Count() >= 2)];
}
