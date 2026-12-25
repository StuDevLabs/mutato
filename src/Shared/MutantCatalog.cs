using System.Text.Json;

namespace Mutato;

/// <summary>One row of the mutant catalog, the file a compiler front-end writes for the CLI: a JSON array of these, one
/// per mutant the instrumented assembly carries. csc-mutato writes every field; fsc-mutato writes the fields up to
/// <see cref="Member"/>, and <see cref="Owner"/>, and leaves the rest to their defaults, which FscRewriter.Tests'
/// catalog parity test pins.
/// <paramref name="Replacement"/> is the exact source text that replaces the span ("" = removed), taken from the
/// original operands so nested schemata never show in a diff.</summary>
/// <param name="Data">One per-element mutant of a large static data table: run, but scored as data coverage rather than
/// test adequacy (docs/DATA-TABLE-MUTANTS.md). The table's one collapse mutant has it false.</param>
/// <param name="StaticInit">The mutant sits in code only static initializers reach: it runs once per process, like a
/// type initializer, so it is routed cold.</param>
/// <param name="Member">A hash of the code of the member the mutant sits in: the run history reuses a verdict only while
/// it is unchanged.</param>
/// <param name="Idiom">A recurring shape the reports group survivors by, such as "fluent-return" or
/// "repeated-call:1204:Map"; null otherwise.</param>
/// <param name="LazyInit">The mutant sits in a lazy initialization of a static field: only the first evaluation decides
/// anything, and a warm worker has made it before the mutant is active, so it is routed cold.</param>
/// <param name="Disabled">A disable comment took the mutant out (ADR 0004), with the reason the report gives: it has an
/// id and a span but no arm in the schemata, so it is never run. Null for every mutant that is woven.</param>
/// <param name="Owner">The member the mutant belongs to as a reader of the source sees it (ADR 0005): a lambda or local
/// function belongs to the member it is written in, an initializer to its field or property, an accessor to its
/// property or event. csc-mutato writes its documentation-comment ID (<c>M:Ns.T.Parse(System.String)</c>); fsc-mutato,
/// which reads no types, its name alone (<c>Ns.Module.parse</c>). Only for selecting and printing:
/// <paramref name="MethodName"/>, which handles and the run history key on, keeps its own attribution. Null when the
/// mutant sits in no member.</param>
internal sealed record CatalogMutant(
    int Id, string DeclaringType, string MethodName, string Category, string Symbol, string Replacement,
    string File, int StartLine, int StartColumn, int EndLine, int EndColumn, string LineText,
    bool Data = false, bool StaticInit = false, string? Member = null, string? Idiom = null, bool LazyInit = false,
    string? Disabled = null, string? Owner = null);

/// <summary>Reads and writes the catalog file. Both C# sides go through here; the F# writer is checked against
/// <see cref="CatalogMutant"/> by a parity test.</summary>
internal static class MutantCatalog
{
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static void Write(string path, IReadOnlyList<CatalogMutant> rows) =>
        File.WriteAllText(path, JsonSerializer.Serialize(rows, Indented));

    public static List<CatalogMutant> Read(string path) =>
        JsonSerializer.Deserialize<List<CatalogMutant>>(File.ReadAllText(path))!;
}
