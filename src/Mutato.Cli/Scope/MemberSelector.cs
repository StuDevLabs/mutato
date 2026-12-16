using System.Text;
using System.Text.RegularExpressions;

namespace Mutato.Cli.Scope;

/// <summary>A <c>--filter</c> entry read as a member (ADR 0005 §2), matched against a mutant's owner: a C#
/// documentation id (<c>M:Ns.T.Parse(System.String)</c>) or an F# binding's name alone (<c>Ns.Module.parse</c>).
/// Unprefixed, the entry is the owner's type, then the member's name in any of the spellings C# readers use
/// (<c>.ctor</c>, <c>this[]</c>, <c>get_X</c>, <c>operator +</c>, <c>Sort&lt;T&gt;</c>, <c>System.IDisposable.Dispose</c>
/// for an explicit implementation), then optionally the parameter types. Prefixed, it is a signature, compared part by
/// part. Case is ignored throughout; an F# owner has no signature, so its parameters are never compared.</summary>
internal static partial class MemberSelector
{
    /// <summary>Does the entry name the member <paramref name="owner"/>?</summary>
    public static bool Matches(string entry, string? owner)
    {
        if (owner is null || Owner.Parse(owner) is not { } o || Entry.Parse(entry) is not { } e)
        {
            return false;
        }
        if (e.Kind is { } kind)
        {
            // A signature names the type in full and the member in one segment.
            if (e.Segments.Count != o.Type.Count + 1
                || o.Kind is { } ownerKind && ownerKind != kind && !(kind == 'M' && AccessorKind(
                    e.Segments[^1].Name) == ownerKind))
            {
                return false;
            }
        }
        if (e.Segments.Count <= o.Type.Count)
        {
            return false;
        }
        for (var i = 0; i < o.Type.Count; i++)
        {
            if (!Same(e.Segments[i].Name, o.Type[i]))
            {
                return false;
            }
        }
        var rest = e.Segments.Skip(o.Type.Count).SelectMany(s => Parts(s.Name)).ToList();
        var last = e.Segments[^1];
        if (!NamesMember(e.Operators ?? Spellings(rest[^1]), rest, o))
        {
            return false;
        }
        if (last.Arity > 0 && o.Arity != last.Arity)
        {
            return false;
        }
        if (o.Kind is null)
        {
            return true;
        }
        // Unprefixed, a name without a parameter list names every overload; a signature without one names the member
        // that has none.
        var wanted = e.Parameters ?? (e.Kind is null ? null : []);
        if (wanted is null)
        {
            return true;
        }
        var have = o.Parameters ?? [];
        return wanted.Count == have.Count && wanted.Zip(have).All(p => p.First.Matches(p.Second));
    }

    /// <summary>A mutant's member as a <c>--filter</c> entry takes it back: <c>Ns.T.Member</c>, with a property,
    /// indexer or event by its own name, constructors as <c>.ctor</c>, and operators by metadata name.</summary>
    public static string? Display(string? owner)
    {
        if (owner is null || Owner.Parse(owner) is not { } o)
        {
            return null;
        }
        var type = string.Join('.', o.TypeRaw);
        if (o.Kind is null)
        {
            return owner;
        }
        var member = o.MemberRaw switch
        {
            "#ctor" => ".ctor",
            "#cctor" => ".cctor",
            "Item" when o.Kind == 'P' && o.Parameters is { Count: > 0 } => "this[]",
            var m => WithoutBraces(m).Replace('#', '.').Replace("``", "`"),
        };
        return $"{type}.{member}";
    }

    /// <summary>The owner as a signature, for a C# owner; null for an F# owner, which has none.</summary>
    public static string? Signature(string? owner) =>
        owner is { Length: > 2 } && owner[1] == ':' ? owner : null;

    /// <summary>The members, of those given, whose type an entry starts with: what a member entry that named nothing
    /// may have meant to name.</summary>
    /// <remarks>Each comes with what the entry has after the type, and the member's name as <see cref="Display"/>
    /// shows it after the type, for a caller to compare the two.</remarks>
    public static IEnumerable<(string Owner, string Wanted, string Member)> OfTypeNamed(string entry,
        IEnumerable<string> owners)
    {
        if (Entry.Parse(entry) is not { } e)
        {
            yield break;
        }
        foreach (var owner in owners)
        {
            if (Owner.Parse(owner) is { } o && e.Segments.Count > o.Type.Count
                && o.Type.Select((t, i) => Same(e.Segments[i].Name, t)).All(x => x)
                && Display(owner) is { } shown)
            {
                yield return (owner, string.Join('.', e.Segments.Skip(o.Type.Count).Select(s => s.Name)),
                    shown[(string.Join('.', o.TypeRaw).Length + 1)..]);
            }
        }
    }

    /// <summary>A signature's member name as the parts an explicit implementation joins with <c>#</c>; a constructor's
    /// <c>#ctor</c> is one part.</summary>
    static string[] Parts(string name) =>
        name.StartsWith('#') ? [name] : WithoutBraces(name).Split('#', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Does what follows the type in an entry name the owner's member: one name, or for an explicit
    /// interface implementation the interface as it is written (its namespace optional) and then the member?</summary>
    static bool NamesMember(IReadOnlyList<string> names, List<string> rest, Owner o)
    {
        var parts = o.MemberParts;
        if (rest.Count == 1 ? parts.Count != 1 : parts.Count < rest.Count)
        {
            return false;
        }
        if (!names.Any(n => Same(n, parts[^1])))
        {
            return false;
        }
        for (var i = 1; i < rest.Count; i++)
        {
            if (!Same(rest[^(i + 1)], parts[^(i + 1)]))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>The metadata names a member name written by a reader may stand for.</summary>
    static IReadOnlyList<string> Spellings(string name)
    {
        var lower = name.ToLowerInvariant();
        var names = new List<string> { name };
        switch (lower)
        {
            case "#ctor" or "ctor" or ".ctor":
                names.Add("#ctor");
                break;
            case "#cctor" or "cctor" or ".cctor":
                names.Add("#cctor");
                break;
            case "this" or "this[]":
                names.Add("Item");
                break;
        }
        foreach (var prefix in (string[])["get_", "set_", "add_", "remove_"])
        {
            if (lower.StartsWith(prefix, StringComparison.Ordinal) && lower.Length > prefix.Length)
            {
                names.Add(name[prefix.Length..]);
            }
        }
        return names;
    }

    static char? AccessorKind(string name) =>
        name.StartsWith("get_", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("set_", StringComparison.OrdinalIgnoreCase) ? 'P'
            : name.StartsWith("add_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("remove_", StringComparison.OrdinalIgnoreCase) ? 'E'
                : null;

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    static readonly Dictionary<string, string[]> OperatorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["+"] = ["op_Addition", "op_UnaryPlus"],
        ["-"] = ["op_Subtraction", "op_UnaryNegation"],
        ["*"] = ["op_Multiply"],
        ["/"] = ["op_Division"],
        ["%"] = ["op_Modulus"],
        ["&"] = ["op_BitwiseAnd"],
        ["|"] = ["op_BitwiseOr"],
        ["^"] = ["op_ExclusiveOr"],
        ["<<"] = ["op_LeftShift"],
        [">>"] = ["op_RightShift"],
        [">>>"] = ["op_UnsignedRightShift"],
        ["=="] = ["op_Equality"],
        ["!="] = ["op_Inequality"],
        ["<"] = ["op_LessThan"],
        [">"] = ["op_GreaterThan"],
        ["<="] = ["op_LessThanOrEqual"],
        [">="] = ["op_GreaterThanOrEqual"],
        ["!"] = ["op_LogicalNot"],
        ["~"] = ["op_OnesComplement"],
        ["++"] = ["op_Increment"],
        ["--"] = ["op_Decrement"],
        ["true"] = ["op_True"],
        ["false"] = ["op_False"],
        ["implicit"] = ["op_Implicit"],
        ["explicit"] = ["op_Explicit"],
    };

    /// <summary>One dotted segment of an entry: a name and the generic arity written on it (0 for none).</summary>
    sealed record Segment(string Name, int Arity);

    /// <summary>An entry, read: its signature kind if prefixed, its dotted segments, the metadata names of an operator
    /// it names, and its parameter types if it lists them.</summary>
    sealed record Entry(char? Kind, IReadOnlyList<Segment> Segments, IReadOnlyList<string>? Operators,
        IReadOnlyList<TypeName>? Parameters)
    {
        public static Entry? Parse(string entry)
        {
            entry = entry.Trim();
            char? kind = null;
            if (entry.Length > 2 && entry[1] == ':' && "MPFE".Contains(char.ToUpperInvariant(entry[0])))
            {
                kind = char.ToUpperInvariant(entry[0]);
                entry = entry[2..];
            }
            IReadOnlyList<TypeName>? parameters = null;
            if (ParameterList(entry) is var (head, list))
            {
                entry = head;
                parameters = list;
            }
            IReadOnlyList<string>? operators = null;
            if (OperatorForm().Match(entry) is { Success: true } op
                && OperatorNames.TryGetValue(op.Groups["op"].Value.Trim(), out var opNames))
            {
                entry = op.Groups["type"].Value + ".op";
                operators = opNames;
            }
            entry = Constructor().Replace(entry, ".#$1");
            var segments = new List<Segment>();
            foreach (var raw in SplitOutside(entry, ['.', '+'], '<', '>'))
            {
                var text = raw.Trim();
                if (text.Length == 0)
                {
                    return null;
                }
                var arity = 0;
                var lt = text.IndexOf('<');
                if (lt > 0)
                {
                    arity = text[lt..].Count(c => c == ',') + 1;
                    text = text[..lt];
                }
                if (BacktickArity().Match(text) is { Success: true } tick)
                {
                    arity = int.Parse(tick.Groups[1].Value);
                    text = text[..tick.Index];
                }
                segments.Add(new Segment(text, arity));
            }
            return segments.Count < 2 ? null : new Entry(kind, segments, operators, parameters);
        }

        /// <summary>The entry without its parameter list, and the list's types: <c>Name(T1, T2)</c>, or an indexer's
        /// <c>this[T]</c>. Null when it has none.</summary>
        static (string Head, IReadOnlyList<TypeName>? Parameters)? ParameterList(string entry)
        {
            var close = entry.Length - 1;
            if (close < 0 || entry[close] is not (')' or ']'))
            {
                return null;
            }
            var open = entry.IndexOf(entry[close] == ')' ? '(' : '[');
            if (open <= 0 || entry[close] == ']' && !entry[..open].EndsWith("this", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            var inner = entry[(open + 1)..close];
            // this[] is the indexer, whatever it takes.
            var parameters = inner.Trim().Length == 0
                ? entry[close] == ']' ? null : []
                : SplitOutside(inner, [','], '<', '>', '{', '}', '(', ')', '[', ']')
                    .Select(TypeName.FromParameter).ToList();
            return (entry[..open], parameters);
        }
    }

    /// <summary>An owner, read: its kind (null for F#), its type's segments without arity, the member's parts (more
    /// than one for an explicit interface implementation), its generic arity, and its parameter types (null for none
    /// written).</summary>
    sealed record Owner(char? Kind, IReadOnlyList<string> TypeRaw, IReadOnlyList<string> Type, string MemberRaw,
        IReadOnlyList<string> MemberParts, int Arity, IReadOnlyList<TypeName>? Parameters)
    {
        public static Owner? Parse(string owner)
        {
            char? kind = null;
            if (owner.Length > 2 && owner[1] == ':')
            {
                kind = owner[0];
                owner = owner[2..];
            }
            IReadOnlyList<TypeName>? parameters = null;
            var tilde = owner.IndexOf('~');
            if (tilde > 0)
            {
                owner = owner[..tilde];
            }
            var open = owner.IndexOf('(');
            if (open > 0 && owner.EndsWith(')'))
            {
                var inner = owner[(open + 1)..^1];
                parameters = inner.Length == 0
                    ? []
                    : SplitOutside(inner, [','], '{', '}', '[', ']').Select(TypeName.Parse).ToList();
                owner = owner[..open];
            }
            var dot = LastDotOutside(owner);
            if (dot <= 0)
            {
                return null;
            }
            var typeRaw = owner[..dot].Split('.');
            var member = owner[(dot + 1)..];
            var arity = 0;
            if (MethodArity().Match(member) is { Success: true } m)
            {
                arity = int.Parse(m.Groups[1].Value);
            }
            var bare = MethodArity().Replace(member, "");
            var parts = WithoutBraces(bare).Split('#', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => BacktickArity().Replace(p, "")).ToList();
            if (bare.StartsWith('#'))
            {
                parts = [bare];
            }
            return new Owner(kind, typeRaw, [.. typeRaw.Select(t => BacktickArity().Replace(t, ""))], member, parts,
                arity, parameters);
        }

        static int LastDotOutside(string s)
        {
            var depth = 0;
            for (var i = s.Length - 1; i >= 0; i--)
            {
                switch (s[i])
                {
                    case '}':
                        depth++;
                        break;
                    case '{':
                        depth--;
                        break;
                    case '.' when depth == 0:
                        return i;
                }
            }
            return -1;
        }
    }

    /// <summary>A parameter type, as a signature or a reader writes it, reduced to what both spell alike: each name by
    /// its last segment with C# keywords as their runtime names, type arguments, and the array, pointer and by-ref
    /// marks. A type parameter in a signature (<c>`0</c>, <c>``0</c>) stands for any type.</summary>
    internal sealed record TypeName(string Name, IReadOnlyList<TypeName> Arguments, string Marks, bool Nullable)
    {
        bool Any => Name.StartsWith('`');

        public bool Matches(TypeName signature)
        {
            if (signature.Any)
            {
                return true;
            }
            if (Nullable)
            {
                var plain = this with { Nullable = false };
                return plain.Matches(signature)
                    || signature is { Name: "nullable", Arguments: [var inner] } && signature.Marks == Marks
                    && (plain with { Marks = "" }).Matches(inner);
            }
            return Same(Name, signature.Name) && Marks == signature.Marks
                && (Arguments.Count == 0 && Name != "valuetuple" || Arguments.Count == signature.Arguments.Count
                    && Arguments.Zip(signature.Arguments).All(p => p.First.Matches(p.Second)));
        }

        /// <summary>A parameter as C# declares it: modifiers, the type, and a name or default value after it, which
        /// are dropped.</summary>
        public static TypeName FromParameter(string parameter)
        {
            var text = parameter.Trim();
            var byRef = false;
            while (Modifier().Match(text) is { Success: true } m)
            {
                byRef |= m.Groups[1].Value is "ref" or "out" or "in";
                text = text[m.Length..];
            }
            var i = 0;
            var type = Read(text, ref i);
            return byRef ? type with { Marks = type.Marks + "@" } : type;
        }

        public static TypeName Parse(string text)
        {
            var i = 0;
            return Read(text.Trim(), ref i);
        }

        static TypeName Read(string s, ref int i)
        {
            Skip(s, ref i);
            string name;
            var arguments = new List<TypeName>();
            if (i < s.Length && s[i] == '(')
            {
                i++;
                name = "valuetuple";
                arguments.AddRange(List(s, ref i, ')'));
            }
            else
            {
                var start = i;
                while (i < s.Length && s[i] is not ('<' or '{' or '>' or '}' or ',' or '[' or ']' or '*' or '@' or '?'
                    or '(' or ')' or ' '))
                {
                    i++;
                    // A nested type in a signature continues after its outer type's arguments: Outer{T}.Inner.
                    if (i < s.Length && s[i] is '<' or '{' && Closing(s, i) is var end && end + 1 < s.Length
                        && s[end + 1] == '.')
                    {
                        i = end + 2;
                    }
                }
                name = s[start..i];
                if (i < s.Length && s[i] is '<' or '{')
                {
                    var close = s[i] == '<' ? '>' : '}';
                    i++;
                    arguments.AddRange(List(s, ref i, close));
                }
            }
            var marks = new StringBuilder();
            var nullable = false;
            while (i < s.Length)
            {
                switch (s[i])
                {
                    case '[':
                        var end = s.IndexOf(']', i);
                        end = end < 0 ? s.Length - 1 : end;
                        marks.Append('[').Append(',', s[i..end].Count(c => c == ',')).Append(']');
                        i = end + 1;
                        continue;
                    case '*' or '@':
                        marks.Append(s[i++]);
                        continue;
                    case '?':
                        nullable = true;
                        i++;
                        continue;
                }
                break;
            }
            return new TypeName(Simple(name), arguments, marks.ToString(), nullable);
        }

        static IEnumerable<TypeName> List(string s, ref int i, char close)
        {
            var items = new List<TypeName>();
            while (i < s.Length)
            {
                items.Add(Read(s, ref i));
                Skip(s, ref i);
                // A tuple element's name: (int count, string name).
                while (i < s.Length && s[i] is not (',' or '>' or '}' or ')'))
                {
                    i++;
                }
                if (i < s.Length && s[i] == ',')
                {
                    i++;
                    continue;
                }
                if (i < s.Length && s[i] == close)
                {
                    i++;
                }
                break;
            }
            return items;
        }

        static int Closing(string s, int open)
        {
            var depth = 0;
            for (var j = open; j < s.Length; j++)
            {
                if (s[j] is '<' or '{')
                {
                    depth++;
                }
                else if (s[j] is '>' or '}' && --depth == 0)
                {
                    return j;
                }
            }
            return s.Length;
        }

        static void Skip(string s, ref int i)
        {
            while (i < s.Length && s[i] == ' ')
            {
                i++;
            }
        }

        static string Simple(string name)
        {
            if (name.StartsWith('`'))
            {
                return name;
            }
            var last = BacktickArity().Replace(name[(name.LastIndexOf('.') + 1)..], "").ToLowerInvariant();
            return Keywords.GetValueOrDefault(last, last);
        }

        static readonly Dictionary<string, string> Keywords = new(StringComparer.Ordinal)
        {
            ["bool"] = "boolean",
            ["sbyte"] = "sbyte",
            ["short"] = "int16",
            ["ushort"] = "uint16",
            ["int"] = "int32",
            ["uint"] = "uint32",
            ["long"] = "int64",
            ["ulong"] = "uint64",
            ["float"] = "single",
            ["nint"] = "intptr",
            ["nuint"] = "uintptr",
        };
    }

    /// <summary>A signature's name without its type-argument lists, however deep.</summary>
    static string WithoutBraces(string s)
    {
        for (var next = Braces().Replace(s, ""); next != s; next = Braces().Replace(s, ""))
        {
            s = next;
        }
        return s;
    }

    static IEnumerable<string> SplitOutside(string s, char[] separators, params char[] brackets)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var b = Array.IndexOf(brackets, s[i]);
            if (b >= 0)
            {
                depth += b % 2 == 0 ? 1 : -1;
            }
            else if (depth == 0 && separators.Contains(s[i]))
            {
                yield return s[start..i];
                start = i + 1;
            }
        }
        yield return s[start..];
    }

    [GeneratedRegex(@"^(?<type>.+?)\.\s*(?:operator\s*(?<op>\S+|true|false)|(?<op>[-+*/%&|^!~<>=]+))$",
        RegexOptions.IgnoreCase)]
    private static partial Regex OperatorForm();

    [GeneratedRegex(@"\.\.(c?ctor)$", RegexOptions.IgnoreCase)]
    private static partial Regex Constructor();

    [GeneratedRegex(@"`+(\d+)$")]
    private static partial Regex BacktickArity();

    [GeneratedRegex(@"``(\d+)")]
    private static partial Regex MethodArity();

    [GeneratedRegex(@"\{[^{}]*\}")]
    private static partial Regex Braces();

    [GeneratedRegex(@"^(ref|out|in|params|this|scoped|readonly)\s+")]
    private static partial Regex Modifier();
}
