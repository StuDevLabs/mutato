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
}
