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
        var filters = Split(csv).Select(StripGenerics).ToArray();
        return filters.Length == 0
            ? _ => true
            : t =>
            {
                var b = StripGenerics(t);
                return filters.Any(f => Reaches(f, b));
            };
    }

    /// <summary>A comma-separated <c>--filter</c> value as its entries, as written. A comma inside brackets separates
    /// parameter or type arguments (<c>Ns.T.Parse(string, int)</c>), not entries.</summary>
    public static string[] Split(string? csv)
    {
        var entries = new List<string>();
        var s = csv ?? "";
        var depth = 0;
        var start = 0;
        for (var i = 0; i <= s.Length; i++)
        {
            var c = i < s.Length ? s[i] : ',';
            // An operator's < (Ns.T.<, operator <) opens nothing: a type argument list follows a name.
            if (c is '(' or '[' or '{' || c == '<' && i > 0 && (char.IsLetterOrDigit(
                    s[i - 1]) || s[i - 1] is '_' or '`'))
            {
                depth++;
            }
            else if (c is ')' or ']' or '>' or '}')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (c == ',' && (depth == 0 || i == s.Length))
            {
                if (s[start..i].Trim() is { Length: > 0 } entry)
                {
                    entries.Add(entry);
                }
                start = i + 1;
                depth = 0;
            }
        }
        return [.. entries];
    }

    /// <summary>Does the <c>--filter</c> entry <paramref name="entry"/> take in the type named <paramref name="type"/>
    /// (as the catalog's <c>DeclaringType</c> names it)?</summary>
    public static bool Selects(string entry, string type) => Reaches(StripGenerics(entry), StripGenerics(type));

    static bool Reaches(string filter, string type) =>
        type == filter || type.StartsWith(filter + ".", StringComparison.Ordinal);

    // Remove every angle-bracket type-parameter/argument group from a type display string:
    // "Ns.Chunk<TEnumerator, TSource>" -> "Ns.Chunk", "Outer<T>.Inner<U>" -> "Outer.Inner".
    // Depth-counted to survive nested generics.
    internal static string StripGenerics(string s)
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
