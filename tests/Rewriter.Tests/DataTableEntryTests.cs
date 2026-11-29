namespace Rewriter.Tests;

/// <summary>
/// A static lookup table written with Add-style entries (<c>{ { "k", "v" }, … }</c>) is data,
/// like the <c>[k] = v</c> form: one collapsed DataTable mutant, not a String mutant per key and
/// value. Markdig's HTML entity table (2,125 pairs in a custom prefix-tree collection) produced
/// 4,264 per-element String mutants, each a cold full-suite run because the table lives in the
/// .cctor.
/// </summary>
public class DataTableEntryTests
{
    private const string Tables = """
        using System.Collections;
        using System.Collections.Generic;

        namespace Probe;

        public sealed class PrefixTree : IEnumerable<KeyValuePair<string, string>>
        {
            private readonly List<KeyValuePair<string, string>> _items = new();
            public void Add(string key, string value) => _items.Add(new(key, value));
            public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => _items.GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        public static class Entities
        {
            private static readonly Dictionary<string, string> Map = new Dictionary<string, string>
            {
                { "amp", "&" }, { "lt", "<" }, { "gt", ">" }, { "quot", "\"" }, { "apos", "'" },
                { "nbsp", " " }, { "copy", "©" }, { "reg", "®" }, { "deg", "°" },
            };

            private static readonly PrefixTree Tree = new PrefixTree
            {
                { "Aacute", "Á" }, { "aacute", "á" }, { "Acirc", "Â" }, { "acirc", "â" },
                { "AElig", "Æ" }, { "aelig", "æ" }, { "Agrave", "À" }, { "agrave", "à" },
                { "Alpha", "Α" },
            };

            public static string? Decode(string name) => Map.TryGetValue(name, out var v) ? v : null;
            public static int Count() { int n = 0; foreach (var _ in Tree) n++; return n; }
        }
        """;

    [Test]
    public async Task Add_style_entries_collapse_into_one_data_table_mutant_per_table()
    {
        var r = Snippets.Rewrite(Tables);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(2).Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.Category == "String" && m.MethodName == ".cctor")).IsEmpty()
            .Because(r.Dump());
    }

    [Test]
    public async Task Data_detail_restores_the_per_element_mutants_as_data()
    {
        var r = Snippets.Rewrite(Tables, dataDetail: true);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "String" && m.Data)).IsEqualTo(36).Because(r.Dump());
    }

    // An Add-style entry whose value is itself a data table: the outer entries AFTER the inner
    // table must stay Data under --data-detail, so finishing the inner table can't clear the flag.
    private const string Nested = """
        using System.Collections.Generic;

        namespace Probe;

        public static class Groups
        {
            private static readonly Dictionary<string, List<string>> Map = new Dictionary<string, List<string>>
            {
                { "first", new List<string> { "a", "b", "c", "d", "e", "f", "g", "h", "i" } },
                { "k2", new List<string>() }, { "k3", new List<string>() }, { "k4", new List<string>() },
                { "k5", new List<string>() }, { "k6", new List<string>() }, { "k7", new List<string>() },
                { "k8", new List<string>() }, { "k9", new List<string>() },
            };

            public static int Count(string key) => Map.TryGetValue(key, out var v) ? v.Count : -1;
        }
        """;

    [Test]
    public async Task Data_detail_keeps_outer_entries_after_a_nested_table_as_data()
    {
        var r = Snippets.Rewrite(Nested, dataDetail: true);
        await Snippets.AssertMutatedCompiles(r);
        var strings = r.Catalog.Where(m => m.Category == "String" && m.MethodName == ".cctor").ToList();
        await Assert.That(strings.Count).IsEqualTo(18).Because(r.Dump());
        await Assert.That(strings.Where(m => !m.Data)).IsEmpty().Because(r.Dump());
    }
}

/// <summary>
/// #684: a table whose VALUES are plain references to static members (SmartFormat's PluralRules,
/// <c>{ "az", Singular }</c> ×149) is data too. The entry holds no logic; the referenced member
/// keeps its own mutants. Locals and parameters are runtime values, not data, so a table of them
/// keeps its per-key mutants.
/// </summary>
public class MemberReferenceTableTests
{
    private const string AddStyle = """
        using System;
        using System.Collections.Generic;

        namespace Probe;

        public static class Rules
        {
            private static Func<int, int> Singular => n => 0;
            private static Func<int, int> English => n => n == 1 ? 0 : 1;
            private static int French(int n) => n < 2 ? 0 : 1;

            private static readonly Dictionary<string, Func<int, int>> Map = new()
            {
                { "az", Singular }, { "bm", Singular }, { "bo", Singular }, { "en", English },
                { "de", English }, { "nl", English }, { "fr", French }, { "ff", French },
                { "kab", Rules.French }, { "ja", Rules.Singular },
            };

            public static int Pick(string lang, int n) => Map.TryGetValue(lang, out var f) ? f(n) : -1;
        }
        """;

    [Test]
    public async Task Add_style_entries_with_member_reference_values_collapse()
    {
        var r = Snippets.Rewrite(AddStyle);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.Category == "String" && m.MethodName == ".cctor")).IsEmpty()
            .Because(r.Dump());
        // The referenced members keep their own logic mutants.
        await Assert.That(r.Catalog.Any(m => m.MethodName != ".cctor")).IsTrue().Because(r.Dump());
    }

    private const string Indexer = """
        using System;
        using System.Collections.Generic;

        namespace Probe;

        public static class Rules
        {
            private static Func<int, int> Singular => n => 0;
            private static Func<int, int> English => n => n == 1 ? 0 : 1;

            private static readonly Dictionary<string, Func<int, int>> Map = new Dictionary<string, Func<int, int>>
            {
                ["az"] = Singular, ["bm"] = Singular, ["bo"] = Singular, ["en"] = English,
                ["de"] = English, ["nl"] = English, ["fr"] = Rules.English, ["ff"] = Rules.Singular,
                ["ja"] = Singular,
            };

            public static int Pick(string lang, int n) => Map.TryGetValue(lang, out var f) ? f(n) : -1;
        }
        """;

    [Test]
    public async Task Indexer_entries_with_member_reference_values_collapse()
    {
        var r = Snippets.Rewrite(Indexer);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.Category == "String" && m.MethodName == ".cctor")).IsEmpty()
            .Because(r.Dump());
    }

    // A read-only target makes the table a data context anywhere, but values naming locals and
    // parameters are runtime inputs: the keys stay mutated one by one.
    private const string Locals = """
        using System;
        using System.Collections.Generic;

        namespace Probe;

        public static class Rules
        {
            public static int Pick(string lang, int n, Func<int, int> one, Func<int, int> other)
            {
                Func<int, int> none = x => 0;
                IReadOnlyDictionary<string, Func<int, int>> map = new Dictionary<string, Func<int, int>>
                {
                    { "az", none }, { "bm", none }, { "bo", none }, { "en", one }, { "de", one },
                    { "nl", one }, { "fr", other }, { "ff", other }, { "ja", none },
                };
                return map.TryGetValue(lang, out var f) ? f(n) : -1;
            }
        }
        """;

    [Test]
    public async Task Entries_naming_locals_and_parameters_are_not_data()
    {
        var r = Snippets.Rewrite(Locals);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(0).Because(r.Dump());
        await Assert.That(r.Catalog.Count(m => m.Category == "String")).IsGreaterThanOrEqualTo(9).Because(r.Dump());
    }

    // A value that calls (`{ "az", Make() }`) runs logic of its own: not a plain reference.
    private const string NotReferences = """
        using System;
        using System.Collections.Generic;

        namespace Probe;

        public static class Rules
        {
            private static Func<int, int> Make() => n => 0;

            private static readonly Dictionary<string, Func<int, int>> Map = new()
            {
                { "az", Make() }, { "bm", Make() }, { "bo", Make() }, { "en", Make() }, { "de", Make() },
                { "nl", Make() }, { "fr", Make() }, { "ff", Make() }, { "ja", Make() },
            };

            public static int Pick(string lang, int n) => Map.TryGetValue(lang, out var f) ? f(n) : -1;
        }
        """;

    [Test]
    public async Task Invocation_values_are_not_references()
    {
        var r = Snippets.Rewrite(NotReferences);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(0).Because(r.Dump());
    }
}
