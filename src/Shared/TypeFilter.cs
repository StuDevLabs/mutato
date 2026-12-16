using System.Text;
using System.Text.RegularExpressions;

namespace Mutato;

/// <summary>
/// The <c>--filter</c> rule, shared by both wrappers and the CLI (ADR 0005): comma-separated selectors, empty = every
/// type. A selector names a namespace, a type (and the types nested in it), or a member of a type. Both sides are
/// compared without type-parameter lists or arities, so a bare filter ("Ns.Chunk") matches a generic type
/// ("Ns.Chunk&lt;TEnumerator, TSource&gt;"), with nested types spelled <c>Outer.Inner</c> or <c>Outer+Inner</c>, and
/// ignoring case. The front-ends instrument every type a selector reaches; which members of it a member selector takes
/// is the CLI's to say, from each mutant's owner.
/// </summary>
internal static partial class TypeFilter
{
    /// <summary>The front-ends' rule: does some entry reach a type, by naming it, a namespace or type around it, or a
    /// member of it?</summary>
    public static Func<string, bool> For(string? csv)
    {
        var filters = Split(csv).Select(Normalize).ToArray();
        return filters.Length == 0
            ? _ => true
            : t =>
            {
                // An extension block's members are its static class's: Ns.Host.extension(int) is reached as Ns.Host.
                var b = ExtensionBlock().Replace(Normalize(t), "");
                return filters.Any(f => Names(f, b) || f.StartsWith(b + ".", StringComparison.OrdinalIgnoreCase));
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
            // An operator's < (Ns.T.<, operator <, operator<=) opens nothing: a type argument list follows a name.
            if (c is '(' or '[' or '{' || c == '<' && i > 0 && (char.IsLetterOrDigit(
                    s[i - 1]) || s[i - 1] is '_' or '`') && !s[..i].EndsWith(
                    "operator",
                    StringComparison.OrdinalIgnoreCase))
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

    /// <summary>Does the <c>--filter</c> entry <paramref name="entry"/> name the type <paramref name="type"/> (as the
    /// catalog's <c>DeclaringType</c> names it), or a namespace or type it is in? A member's signature
    /// (<c>M:</c>, <c>P:</c>, <c>F:</c>, <c>E:</c>) names a member, never a type.</summary>
    public static bool Selects(string entry, string type) =>
        Kind(entry.TrimStart()) is null or 'T' && Names(Normalize(entry.Trim()), Normalize(type));

    static bool Names(string filter, string type) =>
        type.Equals(filter, StringComparison.OrdinalIgnoreCase)
        || type.StartsWith(filter + ".", StringComparison.OrdinalIgnoreCase);

    /// <summary>A type name, or a selector's, as the rule compares it: no <c>T:</c> prefix, no type-parameter lists or
    /// arities, and nested types joined by dots.</summary>
    internal static string Normalize(string s)
    {
        if (Kind(s) is { } kind)
        {
            s = s[2..];
            // A signature's name has no spaces in it (M:Ns.T .Run is M:Ns.T.Run); its parameters may.
            if (kind != 'T')
            {
                var open = s.IndexOf('(');
                var name = open < 0 ? s : s[..open];
                s = string.Concat(name.Where(c => !char.IsWhiteSpace(c))) + (open < 0 ? "" : s[open..]);
            }
        }
        return NestedPlus().Replace(Arity().Replace(StripGenerics(s), ""), ".");
    }

    /// <summary>A documentation id's kind prefix, upper-cased; null for an entry without one.</summary>
    static char? Kind(string s) =>
        s.Length > 2 && s[1] == ':' && "TMPFE".Contains(char.ToUpperInvariant(s[0])) ? char.ToUpperInvariant(s[0])
            : null;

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

    [GeneratedRegex(@"\.extension\(.*\)$")]
    private static partial Regex ExtensionBlock();

    [GeneratedRegex(@"`+\d+")]
    private static partial Regex Arity();

    [GeneratedRegex(@"(?<=\w)\+(?=\w)")]
    private static partial Regex NestedPlus();
}
