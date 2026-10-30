using Microsoft.CodeAnalysis;

// The overload-verified sibling swap, generalised (#410). One mechanism for every "same
// call, opposite method" mutant: `xs.First()` -> `xs.Last()`, `s.StartsWith(p)` ->
// `s.EndsWith(p)`, `Math.Min(a, b)` -> `Math.Max(a, b)`. A table names the TYPE that owns the
// methods and HOW they are called; the semantic model then proves, per call site, that the
// sibling exists for the overload the original resolved to. A new BCL family (#419 `Math`,
// #420 `DateTime`/`TimeSpan`) is a new table, not new code.

/// <summary>How a table's methods are called, which is also how their siblings are found.</summary>
enum SiblingKind
{
    /// <summary>A static extension method called in reduced form (<c>xs.First()</c>).</summary>
    Extension,
    /// <summary>An instance method on the named type (<c>s.StartsWith(p)</c>).</summary>
    Instance,
    /// <summary>A static method qualified by the named type (<c>Math.Min(a, b)</c>).</summary>
    Static,
}

/// <summary>One family of swaps: the methods' containing type (namespace-qualified metadata
/// name), how they are called, the catalog category they report under, and per method the
/// siblings to try in order. The first sibling that exists for the resolved overload wins —
/// one swap per call, like Stryker.</summary>
sealed record SiblingTable(string ContainingType, SiblingKind Kind, string Category,
    IReadOnlyDictionary<string, string[]> Swaps);

static class SiblingSwap
{
    public static readonly SiblingTable Linq = new("System.Linq.Enumerable", SiblingKind.Extension, "Linq",
        new Dictionary<string, string[]>
        {
            ["First"] = ["Last", "Single", "FirstOrDefault"],
            ["FirstOrDefault"] = ["LastOrDefault", "First"],
            ["Last"] = ["First", "Single", "LastOrDefault"],
            ["LastOrDefault"] = ["FirstOrDefault", "Last"],
            ["Single"] = ["First", "Last"],
            ["SingleOrDefault"] = ["FirstOrDefault", "LastOrDefault"],
            ["Min"] = ["Max"],
            ["Max"] = ["Min"],
            ["Sum"] = ["Max", "Min"],
            ["Average"] = ["Sum"],
            // NO Count -> LongCount: it changes the result TYPE (int -> long). Through a
            // `var` local that either breaks compilation statements away (positionally
            // unattributable -> whole-file revert) or compiles into an equivalent mutant.
            ["OrderBy"] = ["OrderByDescending"],
            ["OrderByDescending"] = ["OrderBy"],
            ["ThenBy"] = ["ThenByDescending"],
            ["ThenByDescending"] = ["ThenBy"],
            ["Any"] = ["All"],
            ["All"] = ["Any"],
            ["Skip"] = ["Take"],
            ["Take"] = ["Skip"],
            ["SkipWhile"] = ["TakeWhile"],
            ["TakeWhile"] = ["SkipWhile"],
        });

    // Roadmap tranche 2, row 5 (#414), default-on after measurement
    // (docs/wayfinder/LINQ-ROWS.md): the newer Enumerable siblings, reported under Linq but a
    // table of their own, so adding them moved no row of the table above. Arity is not enough of a proof here: `Count(pred)` and `Sum(selector)`
    // have the same arity and never the same delegate type, and `Count()` over longs has a
    // `Sum()` that returns long. So the rewriter binds each swap before it offers it
    // (SchemataRewriter.SwapBinds): the swapped call must resolve to this sibling on
    // Enumerable and keep the original's return type. `Count -> Sum` is one-way, which leaves
    // `Count()` over a sequence of ints as the only shape it reaches.
    public static readonly SiblingTable LinqExtended = new("System.Linq.Enumerable", SiblingKind.Extension, "Linq",
        new Dictionary<string, string[]>
        {
            ["MaxBy"] = ["MinBy"],
            ["MinBy"] = ["MaxBy"],
            ["Order"] = ["OrderDescending"],
            ["OrderDescending"] = ["Order"],
            ["SkipLast"] = ["TakeLast"],
            ["TakeLast"] = ["SkipLast"],
            ["Append"] = ["Prepend"],
            ["Prepend"] = ["Append"],
            ["Union"] = ["Intersect"],
            ["Intersect"] = ["Union"],
            ["Concat"] = ["Except"],
            ["Except"] = ["Concat"],
            ["Count"] = ["Sum"],
        });

    // Roadmap tranche 1, row 2 (#410), default-on after measurement
    // (docs/wayfinder/STRING-METHOD-SWAP.md). Entry for entry the F#
    // front-end's row 15 (`instanceMethodSwap` in Mutato.FscWrapper/RewriteCore.fs): the
    // front-ends share no assembly, so the two copies are kept in step by hand — change one,
    // change the other. Every pair returns what its sibling returns, and on net10 every
    // overload has a twin except `IndexOf(char, StringComparison)`, which the per-site check
    // below refuses.
    public static readonly SiblingTable StringMethods = new("System.String", SiblingKind.Instance, "StringMethod",
        new Dictionary<string, string[]>
        {
            ["StartsWith"] = ["EndsWith"],
            ["EndsWith"] = ["StartsWith"],
            ["ToUpper"] = ["ToLower"],
            ["ToLower"] = ["ToUpper"],
            ["ToUpperInvariant"] = ["ToLowerInvariant"],
            ["ToLowerInvariant"] = ["ToUpperInvariant"],
            ["TrimStart"] = ["TrimEnd"],
            ["TrimEnd"] = ["TrimStart"],
            ["PadLeft"] = ["PadRight"],
            ["PadRight"] = ["PadLeft"],
            ["IndexOf"] = ["LastIndexOf"],
            ["LastIndexOf"] = ["IndexOf"],
        });

    // Roadmap tranche 3, row 11 (#419), opt-in behind --math-methods after measurement
    // (docs/wayfinder/MATH-DATETIME-SWAPS.md: N fails on rate). Entry for entry the F#
    // front-end's static `Math` table (`staticFnSwap` in Mutato.FscWrapper/RewriteCore.fs),
    // Round <-> Truncate included on both sides: change one, change the other. Every Min, Max,
    // Floor and Ceiling overload has a same-signature twin; Round has a Truncate twin only in
    // its one-argument forms, so `Round(x, digits)` and `Round(x, MidpointRounding)` are
    // refused by the exact-overload proof. MathF holds the same closure, so it reads the same
    // table. Generic math (`T.Min`, `double.Max`) is a different containing type and is not
    // claimed.
    private static readonly Dictionary<string, string[]> MathSwaps = new()
    {
        ["Min"] = ["Max"],
        ["Max"] = ["Min"],
        ["Floor"] = ["Ceiling"],
        ["Ceiling"] = ["Floor"],
        ["Round"] = ["Truncate"],
        ["Truncate"] = ["Round"],
    };

    public static readonly IReadOnlyList<SiblingTable> Math =
    [
        new("System.Math", SiblingKind.Static, "Math", MathSwaps),
        new("System.MathF", SiblingKind.Static, "Math", MathSwaps),
    ];

    // Roadmap tranche 3, row 12 (#420), opt-in behind --date-time-units after measurement
    // (docs/wayfinder/MATH-DATETIME-SWAPS.md: N fails on rate and composition). Entry for entry the
    // F# front-end's row 17 (the `DateTime` rows of `instanceMethodSwap` and the `TimeSpan`
    // half of `staticFnSwap` in Mutato.FscWrapper/RewriteCore.fs): change one, change the
    // other. The float-taking adders pair among themselves and the int-taking AddYears and
    // AddMonths with each other, so no pair crosses families. net9's integer
    // `TimeSpan.From*` overloads swap only where the sibling has the same parameter list
    // (`FromDays(int)` <-> `FromHours(int)`), which the exact-overload proof decides per site.
    private static readonly Dictionary<string, string[]> AdderSwaps = new()
    {
        ["AddDays"] = ["AddHours"],
        ["AddHours"] = ["AddDays"],
        ["AddMinutes"] = ["AddSeconds"],
        ["AddSeconds"] = ["AddMinutes"],
        ["AddMilliseconds"] = ["AddSeconds"],
        ["AddYears"] = ["AddMonths"],
        ["AddMonths"] = ["AddYears"],
    };

    public static readonly IReadOnlyList<SiblingTable> DateTime =
    [
        new("System.DateTime", SiblingKind.Instance, "DateTime", AdderSwaps),
        new("System.DateTimeOffset", SiblingKind.Instance, "DateTime", AdderSwaps),
        new("System.TimeSpan", SiblingKind.Static, "DateTime", new Dictionary<string, string[]>
        {
            ["FromDays"] = ["FromHours"],
            ["FromHours"] = ["FromDays"],
            ["FromMinutes"] = ["FromSeconds"],
            ["FromSeconds"] = ["FromMinutes"],
            ["FromMilliseconds"] = ["FromSeconds"],
        }),
    ];

    /// <summary>Every default-on table the rewriter consults, in lookup order.</summary>
    public static readonly IReadOnlyList<SiblingTable> Tables = [Linq, StringMethods, LinqExtended];

    /// <summary>The default-on tables plus the gated ones asked for.</summary>
    public static IReadOnlyList<SiblingTable> TablesFor(bool math, bool dateTime) =>
        [.. Tables, .. math ? Math : [], .. dateTime ? DateTime : []];

    /// <summary>The swap for a resolved call, or null when no table claims it or no listed
    /// sibling exists for its overload.</summary>
    public static (SiblingTable Table, string Sibling)? Find(IMethodSymbol sym, IReadOnlyList<SiblingTable> tables)
    {
        if (sym.ContainingType is not { } owner)
        {
            return null;
        }

        var ownerName = FullName(owner);
        foreach (var table in tables)
        {
            if (table.ContainingType != ownerName || !IsKind(sym, table.Kind)
                || !table.Swaps.TryGetValue(sym.Name, out var targets))
            {
                continue;
            }

            foreach (var t in targets)
            {
                if (SiblingExists(owner, sym, t, table.Kind))
                {
                    return (table, t);
                }
            }
        }

        return null;
    }

    private static bool IsKind(IMethodSymbol sym, SiblingKind kind) => kind switch
    {
        SiblingKind.Extension => sym.IsExtensionMethod,
        SiblingKind.Instance => !sym.IsStatic,
        SiblingKind.Static => sym.IsStatic && !sym.IsExtensionMethod,
        _ => false,
    };

    private static bool SiblingExists(INamedTypeSymbol owner, IMethodSymbol sym, string name, SiblingKind kind)
    {
        var candidates = owner.GetMembers(name).OfType<IMethodSymbol>();
        if (kind == SiblingKind.Extension)
        {
            // The UNREDUCED parameter count (source included). The sibling must match it
            // exactly: Any() has no predicate, so All (predicate required) is NOT a sibling
            // for it — the old `+ 1` let that through and emitted uncompilable `All()` calls
            // (CS1501, seen on Brighter's InternalBus). Arity alone, because Enumerable's
            // generic signatures do not compare by type across two method definitions.
            var arity = (sym.ReducedFrom ?? sym).Parameters.Length;
            return candidates.Any(
                s => s.IsStatic && s.IsExtensionMethod && (s.ReducedFrom ?? s).Parameters.Length == arity);
        }

        // Instance and static pairs are non-generic BCL methods, so the proof can be exact:
        // a sibling with the resolved overload's own parameter list (types, ref-kinds, params)
        // and its own return type. Overload resolution then binds the swapped name to that
        // twin, or to something the arguments fit at least as well — and since every sibling
        // returns the original's type, the site's type cannot move, which is what keeps a
        // failure from surfacing statements away as an unattributable whole-file revert.
        return candidates.Any(s =>
            s.IsStatic == sym.IsStatic && !s.IsExtensionMethod && !s.IsGenericMethod && !sym.IsGenericMethod
            && s.DeclaredAccessibility == Accessibility.Public
            && SymbolEqualityComparer.Default.Equals(s.ReturnType, sym.ReturnType)
            && s.Parameters.Length == sym.Parameters.Length
            && s.Parameters.Zip(sym.Parameters).All(p =>
                p.First.RefKind == p.Second.RefKind && p.First.IsParams == p.Second.IsParams
                && SymbolEqualityComparer.Default.Equals(p.First.Type, p.Second.Type)));
    }

    // `System.String`, never the `string` keyword ToDisplayString() gives a special type.
    private static string FullName(INamedTypeSymbol t)
    {
        var ns = t.ContainingNamespace;
        var name = t.ContainingType is { } outer ? FullName(outer) + "+" + t.MetadataName : t.MetadataName;
        return t.ContainingType is null && ns is { IsGlobalNamespace: false }
            ? ns.ToDisplayString() + "." + name
            : name;
    }
}
