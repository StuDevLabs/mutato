using System.Text.RegularExpressions;

namespace Mutato.Cli.Scope;

/// <summary>A <c>--filter</c> entry read as a member (ADR 0005 §2), matched against a mutant's owner: a C#
/// documentation id (<c>M:Ns.T.Parse(System.String)</c>) or an F# binding's name alone (<c>Ns.Module.parse</c>).
/// Unprefixed, the entry is the owner's type, then the member's name in any of the spellings C# readers use
/// (<c>.ctor</c>, <c>this[]</c>, <c>get_X</c>, <c>operator +</c>, <c>Sort&lt;T&gt;</c>, <c>System.IDisposable.Dispose</c>
/// for an explicit implementation), then optionally the parameter types. Prefixed, it is a signature: one member, its
/// name, arities and return type as the documentation id has them, its parameter types as either side spells them.
/// Case is ignored throughout; an F# owner has no signature, so its parameters are never compared.</summary>
internal static partial class MemberSelector
{
    /// <summary>Does the entry name the member <paramref name="owner"/>?</summary>
    public static bool Matches(string entry, string? owner) => For(entry)(owner);

    /// <summary>The entry, read once, as a test of owners. <paramref name="isType"/> says whether a dotted name is a
    /// type the code declares: an unprefixed entry's type is then the longest one it starts with, so
    /// <c>Ns.Outer.Inner.Run</c> names the nested type's <c>Run</c>, not <c>Outer</c>'s implementation of
    /// <c>Inner.Run</c>.</summary>
    public static Func<string?, bool> For(string entry, Func<string, bool>? isType = null)
    {
        if (DocId.Parse(entry) is { } signature)
        {
            return owner => owner is not null && DocId.Parse(owner) is { } o && signature.Names(o);
        }
        if (Entry.Parse(entry) is not { } e)
        {
            return _ => false;
        }
        var typeLength = isType is null ? null : e.TypeLength(isType);
        return owner => owner is not null && Owner.Parse(owner) is { } o && e.Names(o, typeLength);
    }

    /// <summary>The entry without a signature's kind prefix: what it names read as a reader's spelling, every overload
    /// of the member included.</summary>
    public static string Unprefixed(string entry) =>
        DocId.KindOf(entry.Trim()) is null ? entry : entry.Trim()[2..];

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
            _ when o.IsIndexer && o.MemberParts.Count == 1 => "this[]",
            var m => Angled(WithoutBraces(m)).Replace('#', '.').Replace("``", "`"),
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
        name.StartsWith('#') ? [name] : Angled(WithoutBraces(name)).Split('#', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A compiler-made name as C# readers see it: <c>{Main}$</c> is <c>&lt;Main&gt;$</c>.</summary>
    static string Angled(string name) => name.Replace('{', '<').Replace('}', '>');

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

    /// <summary>An unprefixed entry, read: its dotted segments, the metadata names of an operator it names, and its
    /// parameter types if it lists them.</summary>
    sealed record Entry(IReadOnlyList<Segment> Segments, IReadOnlyList<string>? Operators,
        IReadOnlyList<TypeName>? Parameters)
    {
        /// <summary>Does the entry name the owner? <paramref name="typeLength"/> is how many segments the entry's
        /// type has, when known: an owner in another type is not named.</summary>
        public bool Names(Owner o, int? typeLength)
        {
            if (Segments.Count <= o.Type.Count || typeLength is { } n && n != o.Type.Count)
            {
                return false;
            }
            for (var i = 0; i < o.Type.Count; i++)
            {
                // An F# owner's type has no arity to compare.
                if (!Same(Segments[i].Name, o.Type[i])
                    || o.Kind is not null && Segments[i].Arity > 0 && Segments[i].Arity != o.TypeArity[i])
                {
                    return false;
                }
            }
            var rest = Segments.Skip(o.Type.Count).SelectMany(s => Parts(s.Name)).ToList();
            // this[] is the indexer whatever its metadata name ([IndexerName]), and nothing else.
            var indexer = Same(rest[^1], "this");
            if (indexer && !o.IsIndexer
                || !NamesMember(indexer ? [o.MemberParts[^1]] : Operators ?? Spellings(rest[^1]), rest, o))
            {
                return false;
            }
            if (Segments[^1].Arity > 0 && o.Arity != Segments[^1].Arity)
            {
                return false;
            }
            // A name without a parameter list names every overload.
            if (o.Kind is null || Parameters is null)
            {
                return true;
            }
            var have = o.Parameters ?? [];
            return Parameters.Count == have.Count && Parameters.Zip(have).All(p => p.First.Matches(p.Second));
        }

        /// <summary>How many segments the longest declared type the entry starts with has, leaving a member after
        /// it; null when it starts with none.</summary>
        public int? TypeLength(Func<string, bool> isType)
        {
            for (var n = Segments.Count - 1; n > 0; n--)
            {
                if (isType(string.Join('.', Segments.Take(n).Select(s => s.Name))))
                {
                    return n;
                }
            }
            return null;
        }

        public static Entry? Parse(string entry)
        {
            entry = Unprefixed(entry).Trim();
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
                    var arguments = text.EndsWith('>') ? text[(lt + 1)..^1] : text[(lt + 1)..];
                    arity = SplitOutside(arguments, [','], '<', '>', '(', ')', '[', ']').Count();
                    text = text[..lt];
                }
                if (BacktickArity().Match(text) is { Success: true } tick)
                {
                    if (!int.TryParse(tick.Groups[1].Value, out arity))
                    {
                        return null;
                    }
                    text = text[..tick.Index];
                }
                segments.Add(new Segment(text, arity));
            }
            return segments.Count < 2 ? null : new Entry(segments, operators, parameters);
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
                    .Select(p => TypeName.FromParameter(p)).ToList();
            return (entry[..open].TrimEnd(), parameters);
        }
    }

    /// <summary>A signature, as an entry or a C# owner writes it: its kind, its type and member as one name (arities and
    /// an explicit implementation's interface, type arguments included), its parameter types (null for none written),
    /// and a conversion's return type.</summary>
    sealed record DocId(char Kind, string Name, IReadOnlyList<TypeName>? Parameters, TypeName? Returns)
    {
        public static char? KindOf(string text) =>
            text.Length > 2 && text[1] == ':' && "MPFE".Contains(char.ToUpperInvariant(text[0]))
                ? char.ToUpperInvariant(text[0])
                : null;

        /// <summary>Is <paramref name="owner"/> the member this signature names? A method signature for a property's
        /// or event's accessor (<c>M:Ns.T.get_X</c>) names the property or event.</summary>
        public bool Names(DocId owner)
        {
            var wanted = owner.Kind is 'P' or 'E' && Kind == 'M' ? AsAccessed() ?? this : this;
            return wanted.Kind == owner.Kind && Same(wanted.Name, owner.Name)
                && (wanted.Parameters ?? []) is var want && (owner.Parameters ?? []) is var have
                && want.Count == have.Count && want.Zip(have).All(p => p.First.Matches(p.Second, strict: true))
                && (wanted.Returns, owner.Returns) switch
                {
                    (null, null) => true,
                    ({ } a, { } b) => a.Matches(b, strict: true),
                    _ => false,
                };
        }

        /// <summary>An accessor's signature as its property's or event's: a setter without its value, an event's
        /// accessor without its handler. Null for a method that is no accessor.</summary>
        DocId? AsAccessed()
        {
            // An explicit implementation's accessor follows its interface: Ns.T.Ns#IFoo#get_X.
            var dot = Name.LastIndexOfAny(['.', '#']);
            var member = Name[(dot + 1)..];
            var parameters = Parameters ?? [];
            return AccessorKind(member) is not { } kind ? null
                : this with
                {
                    Kind = kind,
                    Name = Name[..(dot + 1)] + member[(member.IndexOf('_') + 1)..],
                    Parameters = member.StartsWith("get_", StringComparison.OrdinalIgnoreCase) || parameters.Count == 0
                        ? parameters
                        : parameters.Take(parameters.Count - 1).ToList(),
                    Returns = null,
                };
        }

        public static DocId? Parse(string text)
        {
            text = text.Trim();
            if (KindOf(text) is not { } kind)
            {
                return null;
            }
            text = text[2..];
            TypeName? returns = null;
            var tilde = text.IndexOf('~');
            if (tilde > 0)
            {
                returns = TypeName.FromParameter(text[(tilde + 1)..], docId: true);
                text = text[..tilde];
            }
            IReadOnlyList<TypeName>? parameters = null;
            var open = text.IndexOf('(');
            if (open > 0 && text.EndsWith(')'))
            {
                var inner = text[(open + 1)..^1];
                parameters = inner.Trim().Length == 0
                    ? []
                    : SplitOutside(inner, [','], '{', '}', '<', '>', '[', ']', '(', ')')
                        .Select(p => TypeName.FromParameter(p, docId: true)).ToList();
                text = text[..open];
            }
            return new DocId(kind, string.Concat(text.Where(c => !char.IsWhiteSpace(c))), parameters, returns);
        }
    }

    /// <summary>An owner, read: its kind (null for F#), its type's segments without arity and their arities, the
    /// member's parts (more than one for an explicit interface implementation), its generic arity, and its parameter
    /// types (null for none written).</summary>
    sealed record Owner(char? Kind, IReadOnlyList<string> TypeRaw, IReadOnlyList<string> Type,
        IReadOnlyList<int> TypeArity, string MemberRaw, IReadOnlyList<string> MemberParts, int Arity,
        IReadOnlyList<TypeName>? Parameters)
    {
        public bool IsIndexer => Kind == 'P' && Parameters is { Count: > 0 };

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
                    : SplitOutside(inner, [','], '{', '}', '[', ']').Select(p => TypeName.FromParameter(p, docId: true))
                        .ToList();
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
            var parts = Angled(WithoutBraces(bare)).Split('#', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => BacktickArity().Replace(p, "")).ToList();
            if (bare.StartsWith('#'))
            {
                parts = [bare];
            }
            return new Owner(kind, typeRaw, [.. typeRaw.Select(t => BacktickArity().Replace(t, ""))],
                [
                    .. typeRaw.Select(
                        t => BacktickArity().Match(t) is { Success: true } a ? int.Parse(a.Groups[1].Value) : 0)
                ],
                member, parts, arity, parameters);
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

    /// <summary>A parameter type, as a signature or a reader writes it, reduced to what both spell alike: the name's
    /// last segment with C# keywords as their runtime names, the name in full when it is written qualified, the type
    /// arguments, those of the types it is nested in, and the array, pointer and by-ref marks, arrays in the order a
    /// signature writes them. A reader's name that may be a type parameter stands for a signature's (<c>`0</c>,
    /// <c>``0</c>) with the same marks.</summary>
    internal sealed record TypeName(string Name, string? Qualified, IReadOnlyList<TypeName> Arguments,
        IReadOnlyList<TypeName> Outer, string Marks, bool Nullable)
    {
        bool Any => Name.StartsWith('`');

        /// <summary>Is this type, as an entry writes it, the <paramref name="signature"/>'s? <paramref name="strict"/>
        /// for an entry that is itself a signature, whose type parameters are written as the signature's.</summary>
        public bool Matches(TypeName signature, bool strict = false)
        {
            if (Any || signature.Any)
            {
                return signature.Any && Marks == signature.Marks
                    && (Any ? Name == signature.Name : !strict && MayBeTypeParameter);
            }
            if (Nullable)
            {
                // int? is Nullable<int>; string? is string.
                var plain = this with { Nullable = false };
                return signature is { Name: "nullable", Arguments: [var inner] } && signature.Marks == Marks
                    && (plain with { Marks = "" }).Matches(inner, strict)
                    || !ValueTypes.Contains(Name) && plain.Matches(signature, strict);
            }
            return Same(Name, signature.Name) && Marks == signature.Marks
                && (Qualified is null || signature.Qualified is null || (strict
                    ? Qualified == signature.Qualified
                    : EndsWithName(signature.Qualified, Qualified) || EndsWithName(Qualified, signature.Qualified)))
                && (Outer.Count == 0 || Outer.Count == signature.Outer.Count
                    && Outer.Zip(signature.Outer).All(p => p.First.Matches(p.Second, strict)))
                && Arguments.Count == signature.Arguments.Count
                && Arguments.Zip(signature.Arguments).All(p => p.First.Matches(p.Second, strict));
        }

        /// <summary>Could a reader's name be a type parameter (<c>T</c>, <c>TKey</c>): simple, without type arguments,
        /// and no built-in type?</summary>
        bool MayBeTypeParameter =>
            Qualified is null && Arguments.Count == 0 && Outer.Count == 0 && !ValueTypes.Contains(Name)
            && Name is not ("string" or "object");

        /// <summary>Is <paramref name="name"/> <paramref name="tail"/>, or does it end with it after a dot?</summary>
        static bool EndsWithName(string name, string tail) =>
            name == tail || name.EndsWith("." + tail, StringComparison.Ordinal);

        static readonly HashSet<string> ValueTypes = new(StringComparer.Ordinal)
        {
            "boolean",
            "byte",
            "sbyte",
            "char",
            "int16",
            "uint16",
            "int32",
            "uint32",
            "int64",
            "uint64",
            "int128",
            "uint128",
            "single",
            "double",
            "half",
            "decimal",
            "intptr",
            "uintptr",
            "datetime",
            "datetimeoffset",
            "dateonly",
            "timeonly",
            "timespan",
            "guid",
            "valuetuple",
        };

        /// <summary>A parameter as C# declares it: modifiers, the type, and a name or default value after it, which
        /// are dropped.</summary>
        /// <para><paramref name="docId"/> for a signature's, which writes an array of arrays inside out.</para>
        public static TypeName FromParameter(string parameter, bool docId = false)
        {
            var text = parameter.Trim();
            var byRef = false;
            while (Modifier().Match(text) is { Success: true } m)
            {
                byRef |= m.Groups[1].Value.ToLowerInvariant() is "ref" or "out" or "in";
                text = text[m.Length..];
            }
            var i = 0;
            var type = Read(text, ref i, docId);
            return byRef ? type with { Marks = type.Marks + "@" } : type;
        }

        static TypeName Read(string s, ref int i, bool docId)
        {
            Skip(s, ref i);
            string name;
            var arguments = new List<TypeName>();
            var outer = new List<TypeName>();
            if (i < s.Length && s[i] == '(')
            {
                i++;
                name = "valuetuple";
                arguments.AddRange(List(s, ref i, ')', docId));
            }
            else
            {
                var start = i;
                while (i < s.Length && s[i] is not ('<' or '{' or '>' or '}' or ',' or '[' or ']' or '*' or '@' or '?'
                    or '(' or ')' or ' '))
                {
                    i++;
                    // A nested type continues after its outer type's arguments: Outer{T}.Inner, Outer<T>+Inner.
                    if (i < s.Length && s[i] is '<' or '{' && Closing(s, i) is var end && end + 1 < s.Length
                        && s[end + 1] is '.' or '+')
                    {
                        var j = i + 1;
                        outer.AddRange(List(s, ref j, s[i] == '<' ? '>' : '}', docId));
                        i = end + 2;
                    }
                }
                name = s[start..i];
                if (i < s.Length && s[i] is '<' or '{')
                {
                    var close = s[i] == '<' ? '>' : '}';
                    i++;
                    arguments.AddRange(List(s, ref i, close, docId));
                }
            }
            var marks = new List<string>();
            var nullable = false;
            while (i < s.Length)
            {
                switch (s[i])
                {
                    case '[':
                        var end = s.IndexOf(']', i);
                        end = end < 0 ? s.Length - 1 : end;
                        marks.Add($"[{new string(',', s[i..end].Count(c => c == ','))}]");
                        i = end + 1;
                        continue;
                    case '*' or '@':
                        marks.Add(s[i++].ToString());
                        continue;
                    // int?[] is an array of Nullable<int>; int[]? an array that may be null.
                    case '?':
                        nullable |= marks.Count == 0;
                        i++;
                        continue;
                }
                break;
            }
            return new TypeName(Simple(name), Qualify(name), arguments, outer, string.Concat(
                docId ? marks : InsideOut(marks)),
                nullable);
        }

        /// <summary>A reader's array marks as a signature writes them: C# reads int[][,] as an array of int[,], which
        /// a signature writes element first, Int32[0:,0:][].</summary>
        static List<string> InsideOut(List<string> marks)
        {
            var result = new List<string>(marks.Count);
            for (var k = 0; k < marks.Count;)
            {
                var run = marks.Skip(k).TakeWhile(m => m.StartsWith('[')).ToList();
                if (run.Count == 0)
                {
                    result.Add(marks[k++]);
                    continue;
                }
                run.Reverse();
                result.AddRange(run);
                k += run.Count;
            }
            return result;
        }

        static IEnumerable<TypeName> List(string s, ref int i, char close, bool docId)
        {
            var items = new List<TypeName>();
            while (i < s.Length)
            {
                items.Add(Read(s, ref i, docId));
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
            name = name.Replace('+', '.');
            var last = BacktickArity().Replace(name[(name.LastIndexOf('.') + 1)..], "").ToLowerInvariant();
            return Keywords.GetValueOrDefault(last, last);
        }

        /// <summary>A dotted name as compared in full: no type arguments or arities. Null for a simple name.</summary>
        static string? Qualify(string name)
        {
            if (name.StartsWith('`'))
            {
                return null;
            }
            var bare = WithoutBraces(TypeFilter.StripGenerics(name)).Replace('+', '.');
            return bare.Contains('.')
                ? string.Join('.', bare.Split('.').Select(p => BacktickArity().Replace(p, ""))).ToLowerInvariant()
                : null;
        }

        static readonly Dictionary<string, string> Keywords = new(StringComparer.Ordinal)
        {
            ["bool"] = "boolean",
            ["sbyte"] = "sbyte",
            ["short"] = "int16",
            ["ushort"] = "uint16",
            ["int"] = "int32",
            ["dynamic"] = "object",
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
        char? quote = null;
        for (var i = 0; i < s.Length; i++)
        {
            // A default value's string or character literal separates nothing: (string sep = ",").
            if (quote is { } q)
            {
                if (s[i] == '\\')
                {
                    i++;
                }
                else if (s[i] == q)
                {
                    quote = null;
                }
                continue;
            }
            if (s[i] is '"' or '\'')
            {
                quote = s[i];
                continue;
            }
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

    [GeneratedRegex(@"(?<=[\w`])\{[^{}]*\}")]
    private static partial Regex Braces();

    [GeneratedRegex(@"^(ref|out|in|params|this|scoped|readonly)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex Modifier();
}
