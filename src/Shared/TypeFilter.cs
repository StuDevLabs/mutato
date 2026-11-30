using System.Text;

namespace Mutato;

/// <summary>
/// The <c>--filter</c> rule, shared by both wrappers: comma-separated declaring-type prefixes, empty = every type. Both
/// sides are compared with type-parameter lists stripped, so a bare filter ("Ns.Chunk") matches a generic type
/// ("Ns.Chunk&lt;TEnumerator, TSource&gt;"); otherwise whole libraries of generic structs (LINQ operators, etc.) are
/// unfilterable.
/// </summary>
internal static class TypeFilter
{
    public static Func<string, bool> For(string? csv)
    {
        var filters = (csv ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(StripGenerics).ToArray();
        return filters.Length == 0
            ? _ => true
            : t =>
            {
                var b = StripGenerics(t);
                return filters.Any(f => b == f || b.StartsWith(f + ".", StringComparison.Ordinal));
            };
    }

    // Remove every angle-bracket type-parameter/argument group from a type display string:
    // "Ns.Chunk<TEnumerator, TSource>" -> "Ns.Chunk", "Outer<T>.Inner<U>" -> "Outer.Inner".
    // Depth-counted to survive nested generics.
    static string StripGenerics(string s)
    {
        if (s.IndexOf('<') < 0)
        {
            return s;
        }
        var sb = new StringBuilder(s.Length);
        int depth = 0;
        foreach (var c in s)
        {
            if (c == '<')
            {
                depth++;
            }
            else if (c == '>')
            {
                if (depth > 0)
                {
                    depth--;
                }
            }
            else if (depth == 0)
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}
