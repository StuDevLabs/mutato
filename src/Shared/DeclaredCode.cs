using System.Text.Json;

namespace Mutato;

/// <summary>What one compile of a target declares, for the CLI to check each selector against (ADR 0005): every user
/// source file it compiles, and, when the run has a <c>--filter</c>, every type those files declare, named as the
/// catalog's <c>DeclaringType</c> names them. Both compiler front-ends write it beside the catalog on every
/// instrumented compile, before <c>--files</c>, <c>--since</c> and <c>--filter</c> narrow anything: a selector is
/// checked against the code, not against what the other scopes left of it.</summary>
/// <param name="Types">Null when the compile had no type filter to check.</param>
/// <param name="Members">The members of the types the filter reaches, each as a mutant's <c>Owner</c> names it, mutants
/// or not, so a member selector can tell "names no member" from "a member with nothing to mutate". Null when the
/// compile had no type filter.</param>
internal sealed record DeclaredCode(IReadOnlyList<string> Files, IReadOnlyList<string>? Types,
    IReadOnlyList<string>? Members = null)
{
    static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string PathFor(string catalogPath) => catalogPath + ".declared";

    public static void Write(string catalogPath, IEnumerable<string> files, IEnumerable<string>? types,
        IEnumerable<string>? members)
    {
        try
        {
            // Gone first: a write that fails leaves no record, which the CLI reads as "can't check", rather than the
            // last compile's, which it would check this one's selectors against.
            File.Delete(PathFor(catalogPath));
            var code = new DeclaredCode(Sorted(files)!, Sorted(types), Sorted(members));
            File.WriteAllText(PathFor(catalogPath), JsonSerializer.Serialize(code, Options));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static IReadOnlyList<string>? Sorted(IEnumerable<string>? names) =>
        names is null ? null : [.. names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>The record beside <paramref name="catalogPath"/>; null when there is none or it can't be read.</summary>
    public static DeclaredCode? Read(string catalogPath)
    {
        try
        {
            return JsonSerializer.Deserialize<DeclaredCode>(File.ReadAllText(PathFor(catalogPath)), Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
