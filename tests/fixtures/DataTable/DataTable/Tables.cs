namespace DataTable;

using System;
using System.Collections.Generic;

// Pins the static-data-table collapse (A3) and its "effectively immutable by target
// type" extension. Each large all-literal collection in a DATA context collapses to one
// `DataTable` higher-order mutant; mutable-typed and sub-threshold tables keep mutating
// element-by-element. See docs/DATA-TABLE-MUTANTS.md.
public static class Tables
{
    // (1) static readonly reference table (collection initializer) -> ONE DataTable HOM.
    private static readonly HashSet<string> Stop = new()
    {
        "a", "able", "about", "across", "after", "all", "almost", "also", "am", "among",
    };
    public static bool IsStop(string w) => Stop.Contains(w);

    // (2) IReadOnlyList<int> LOCAL literal table — author-declared immutable -> collapses.
    public static int SumFirstTwo()
    {
        IReadOnlyList<int> t = new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
        return t[0] + t[1];
    }

    // (3) ReadOnlySpan<char> LOCAL via collection expression — read-only ref struct -> collapses.
    public static int VowelCount(string s)
    {
        ReadOnlySpan<char> vowels = ['a', 'e', 'i', 'o', 'u', 'A', 'E', 'I', 'O', 'U'];
        int n = 0;
        foreach (var c in s)
        {
            if (vowels.IndexOf(c) >= 0)
            {
                n++;
            }
        }
        return n;
    }

    // (4) BARE mutable-typed local (var -> string[]) — NOT collapsed; each entry still
    //     gets its own String mutant.
    public static string Pick(int i)
    {
        var table = new[] { "aa", "bb", "cc", "dd", "ee", "ff", "gg", "hh", "ii", "jj" };
        return table[i];
    }

    // (5) sub-threshold static table — NOT collapsed (below DataTableMinElements).
    private static readonly string[] Small = { "x", "y", "z" };
    public static bool IsSmall(string w) => Array.IndexOf(Small, w) >= 0;

    // (6) static readonly DICTIONARY/indexer lookup table (`{ [k] = new(...) }`) whose values
    //     are small records built from string literals — a very common idiom (JSON-schema maps,
    //     format tables). This is DATA, not logic: it collapses to ONE DataTable HOM (A3's
    //     dictionary extension). None of the key or value literals ("boolean", "uuid", …) may
    //     become an individual String "" mutant.
    public sealed record Schema(string Type, string? Format = null);
    private static readonly Dictionary<string, Schema> TypeSchemas = new()
    {
        ["bool"] = new("boolean"),
        ["int"] = new("integer"),
        ["long"] = new("integer"),
        ["float"] = new("number"),
        ["double"] = new("number"),
        ["string"] = new("string"),
        ["datetime"] = new("string", "date-time"),
        ["guid"] = new("string", "uuid"),
        ["uri"] = new("string", "uri"),
    };
    public static string SchemaType(string key) => TypeSchemas[key].Type;
}
