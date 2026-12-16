namespace Mutato.Cli.Scope;

/// <summary>The zero-match guard (ADR 0005): every selector must name something in the run's code, or the run stops
/// before the baseline. Each entry is checked on its own, against what the targets declare before any other scope
/// narrows them, so one entry that matches can't hide another that doesn't, and a selector whose code another scope
/// then empties is an empty scope, not a miss.</summary>
internal static class SelectorGuard
{
    /// <summary>Where a run's selectors came from, for a miss to say which to fix.</summary>
    /// <param name="FilterFromConfig">The <c>--filter</c> entries are the config's <c>filter</c>.</param>
    /// <param name="FilesFromConfig">The <c>--files</c> entries are the config's <c>files</c>.</param>
    internal sealed record Origin(bool FilterFromConfig, bool FilesFromConfig);

    /// <summary>One line per selector that names nothing in <paramref name="declared"/> (one record per target), with
    /// what it might have meant; empty when each names something. A record without types and members can't check a
    /// filter, so a filter is checked only when every target recorded both.</summary>
    public static IReadOnlyList<string> Misses(string? filter, string? files, IReadOnlyList<Declared> declared,
        Origin origin, Func<string, int?>? lineCount = null)
    {
        lineCount ??= LineCount;
        var misses = new List<string>();
        var where = Targets(declared.Select(d => d.Target).ToList());
        if (declared.Count > 0 && declared.All(d => d.Code is { Types: not null, Members: not null }))
        {
            var types = declared.SelectMany(d => d.Code.Types!).Distinct(StringComparer.Ordinal).ToList();
            var members = declared.SelectMany(d => d.Code.Members!).Distinct(StringComparer.Ordinal).ToList();
            var isType = new HashSet<string>(types.Select(TypeFilter.Normalize), StringComparer.OrdinalIgnoreCase);
            foreach (var entry in TypeFilter.Split(filter))
            {
                if (!types.Any(t => TypeFilter.Selects(entry, t))
                    && !members.Any(MemberSelector.For(entry, isType.Contains)))
                {
                    misses.Add($"{Name(origin.FilterFromConfig, "filter")} entry '{entry}' names no type, namespace "
                        + $"or member in {where}.{Suggest(MemberSuggestions(entry, members) ?? TypeSuggestions(entry, types))}");
                }
            }
        }

        var sources = declared.SelectMany(d => d.Code.Files).Distinct(StringComparer.Ordinal).ToList();
        foreach (var selector in FileSelector.Split(files))
        {
            var matched = sources.Where(selector.Matches).ToList();
            if (matched.Count == 0)
            {
                misses.Add($"{Name(origin.FilesFromConfig, "files")} entry '{selector.Entry}' matches no source file "
                    + $"of {where}.{Suggest(FileSuggestions(selector.Glob, sources))}");
                continue;
            }
            if (selector.HasRange
                && matched.Select(f => (File: f, Lines: lineCount(f))).ToList() is var lengths
                && lengths.All(l => l.Lines is { } n && selector.From > n))
            {
                var ends = string.Join(", ", lengths.Take(3).Select(l => $"{Display(l.File)} has {l.Lines} lines"));
                misses.Add($"{Name(origin.FilesFromConfig, "files")} entry '{selector.Entry}' starts past the end of "
                    + $"every file it matches: {ends}{(lengths.Count > 3 ? ", …" : "")}.");
            }
        }
        return misses;
    }

    /// <summary>One target's record, with the name a message gives the target.</summary>
    internal sealed record Declared(string Target, DeclaredCode Code);

    static string Name(bool fromConfig, string option) => fromConfig ? $"the config's {option}" : $"--{option}";

    static string Targets(IReadOnlyList<string> targets) => targets.Distinct().ToList() switch
    {
        [var only] => only,
        [var a, var b] => $"{a} or {b}",
        var several => $"any of {string.Join(", ", several)}",
    };

    static string Suggest(IReadOnlyList<string> candidates) =>
        candidates.Count == 0 ? "" : $" Did you mean {string.Join(" or ", candidates)}?";

    /// <summary>For an entry that starts with a declared type, that type's members it may have meant: the overloads
    /// of the member it names, by signature, when only its parameters are wrong; else the members nearest it by edit
    /// distance. Null when it starts with no declared type, or no member is near.</summary>
    internal static IReadOnlyList<string>? MemberSuggestions(string entry, IReadOnlyList<string> members)
    {
        // A signature's overloads are those of the member its name names.
        var open = entry.IndexOfAny(['(', '~']);
        var head = MemberSelector.Unprefixed(open > 0 ? entry[..open].Trim() : entry);
        var ofType = MemberSelector.OfTypeNamed(head, members).ToList();
        if (ofType.Count == 0)
        {
            return null;
        }
        if ((open > 0 || head != entry) && ofType.Where(o => MemberSelector.Matches(head, o.Owner)).ToList() is
            { Count: > 0 } overloads)
        {
            return [
                .. overloads.Select(o => MemberSelector.Signature(o.Owner) ?? o.Owner).Order(StringComparer.Ordinal)
                    .Take(3)
            ];
        }
        var scored = ofType
            .Select(o => (Shown: MemberSelector.Display(o.Owner)!, o.Wanted,
                Distance: Distance(o.Wanted.ToLowerInvariant(), o.Member.ToLowerInvariant())))
            .Where(x => x.Distance <= Math.Max(2, x.Wanted.Length / 4))
            .ToList();
        if (scored.Count == 0)
        {
            return null;
        }
        var best = scored.Min(x => x.Distance);
        return [
            .. scored.Where(x => x.Distance == best).Select(x => x.Shown).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).Take(3)
        ];
    }

    /// <summary>A declared type the entry names part of: the type a member-shaped entry starts with, the full name of
    /// a type the entry ends with, or the types and namespaces nearest it by edit distance.</summary>
    internal static IReadOnlyList<string> TypeSuggestions(string entry, IReadOnlyList<string> types)
    {
        var bare = types.Select(Bare).Distinct(StringComparer.Ordinal).ToList();
        var wanted = Bare(entry);
        // A member, or a type nested deeper than any declared: the longest declared type it starts with.
        if (bare.Where(t => wanted.StartsWith(t + ".", StringComparison.OrdinalIgnoreCase)).MaxBy(t => t.Length) is
            { } outer)
        {
            return [outer];
        }
        // A short type name, with or without a member: the full names that end with it.
        var tails = bare
            .Select(t => (Type: t, After: TailMatch(wanted, t)))
            .Where(x => x.After is not null)
            .Select(x => x.Type + x.After)
            .Take(3)
            .ToList();
        if (tails.Count > 0)
        {
            return tails;
        }
        var names = bare.Concat(bare.SelectMany(Namespaces)).Distinct(StringComparer.Ordinal);
        return Nearest(wanted, names, n => n);
    }

    /// <summary>When <paramref name="entry"/> starts with a short name of <paramref name="type"/> (its last segments),
    /// what follows that name in the entry (<c>""</c> for none); otherwise null.</summary>
    static string? TailMatch(string entry, string type)
    {
        var segments = type.Split('.');
        for (var k = 1; k < segments.Length; k++)
        {
            var tail = string.Join('.', segments[k..]);
            if (entry.Equals(tail, StringComparison.OrdinalIgnoreCase)
                || entry.StartsWith(tail + ".", StringComparison.OrdinalIgnoreCase))
            {
                return entry[tail.Length..];
            }
        }
        return null;
    }

    static IEnumerable<string> Namespaces(string type)
    {
        for (var dot = type.LastIndexOf('.'); dot > 0; dot = type.LastIndexOf('.', dot - 1))
        {
            yield return type[..dot];
        }
    }

    /// <summary>The source files nearest a glob with no wildcard in it, by file name, as their paths from the working
    /// directory.</summary>
    internal static IReadOnlyList<string> FileSuggestions(string glob, IReadOnlyList<string> files)
    {
        if (glob.IndexOfAny(['*', '?']) >= 0)
        {
            return [];
        }
        var name = Path.GetFileName(glob.Replace('\\', '/'));
        return Nearest(name, files, f => Path.GetFileName(f)).Select(Display).ToList();
    }

    /// <summary>The candidates closest to <paramref name="wanted"/> by edit distance, ignoring case: those at the
    /// least distance, when it is small for the name's length.</summary>
    static IReadOnlyList<string> Nearest(string wanted, IEnumerable<string> candidates, Func<string, string> key)
    {
        var scored = candidates
            .Select(c => (Candidate: c, Distance: Distance(wanted.ToLowerInvariant(), key(c).ToLowerInvariant())))
            .Where(x => x.Distance <= Math.Max(2, wanted.Length / 4))
            .ToList();
        if (scored.Count == 0)
        {
            return [];
        }
        var best = scored.Min(x => x.Distance);
        return [
            .. scored.Where(x => x.Distance == best).Select(x => x.Candidate).Order(StringComparer.Ordinal).Take(3)
        ];
    }

    /// <summary>Levenshtein distance.</summary>
    internal static int Distance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var substitute = previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1);
                current[j] = Math.Min(substitute, Math.Min(previous[j], current[j - 1]) + 1);
            }
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }

    /// <summary>A type name as a filter compares it: without its type-parameter lists.</summary>
    static string Bare(string type) => TypeFilter.StripGenerics(type);

    static string Display(string path)
    {
        var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), path);
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative.Replace('\\', '/');
    }

    static int? LineCount(string path)
    {
        try
        {
            return File.ReadLines(path).Count();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
