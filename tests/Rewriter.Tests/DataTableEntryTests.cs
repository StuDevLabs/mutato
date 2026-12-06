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
        // The referenced members keep their own logic mutants (Singular's `n => 0` has none to keep).
        await Assert.That(r.Catalog.Any(m => m.MethodName == "get_English")).IsTrue().Because(r.Dump());
        await Assert.That(r.Catalog.Any(m => m.MethodName == "French")).IsTrue().Because(r.Dump());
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

    // Both tables are data contexts (a read-only target in a method body, and a table factory), but
    // values naming locals and parameters are runtime inputs: the keys stay mutated one by one.
    private const string Locals = """
        using System;
        using System.Collections.Generic;
        using System.Linq;

        namespace Probe;

        public static class Rules
        {
            public static int Pick(string lang, int n, Func<int, int> one, Func<int, int> other)
            {
                Func<int, int> none = x => 0;
                IReadOnlyCollection<KeyValuePair<string, Func<int, int>>> map = new Dictionary<string, Func<int, int>>
                {
                    { "az", none }, { "bm", none }, { "bo", none }, { "en", one }, { "de", one },
                    { "nl", one }, { "fr", other }, { "ff", other }, { "ja", none },
                };
                return map.FirstOrDefault(p => p.Key == lang).Value?.Invoke(n) ?? -1;
            }

            public static Dictionary<string, Func<int, int>> Make(Func<int, int> one, Func<int, int> other) => new()
            {
                ["az"] = one, ["bm"] = one, ["bo"] = one, ["en"] = other, ["de"] = other,
                ["nl"] = other, ["fr"] = one, ["ff"] = one, ["ja"] = other,
            };
        }
        """;

    [Test]
    public async Task Entries_naming_locals_and_parameters_are_not_data()
    {
        var r = Snippets.Rewrite(Locals);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(0).Because(r.Dump());
        await Assert.That(r.Catalog.Count(m => m.Category == "String" && m.Replacement == "\"\"")).IsEqualTo(18)
            .Because(r.Dump());
    }

    // Values bound to an instance (its own method groups and properties, or a parameter's method
    // group `receiver.Rule` in a static factory) depend on that instance, so the table is not data.
    private const string InstanceBound = """
        using System;
        using System.Collections.Generic;

        namespace Probe;

        public sealed class Rules
        {
            private readonly int _offset;
            public Rules(int offset) => _offset = offset;

            private int Rule(int n) => n + _offset;
            private Func<int, int> Other => n => n - _offset;

            public Dictionary<string, Func<int, int>> Methods() => new()
            {
                { "az", Rule }, { "bm", Rule }, { "bo", Rule }, { "en", Rule }, { "de", Rule },
                { "nl", Rule }, { "fr", Rule }, { "ff", Rule }, { "ja", Rule },
            };

            public static Dictionary<string, Func<int, int>> FromBound(Rules receiver) => new()
            {
                { "az", receiver.Rule }, { "bm", receiver.Rule }, { "bo", receiver.Rule }, { "en", receiver.Rule },
                { "de", receiver.Rule }, { "nl", receiver.Rule }, { "fr", receiver.Rule }, { "ff", receiver.Rule },
                { "ja", receiver.Rule },
            };

            public Dictionary<string, Func<int, int>> Properties() => new()
            {
                ["az"] = Other, ["bm"] = Other, ["bo"] = Other, ["en"] = Other, ["de"] = Other,
                ["nl"] = Other, ["fr"] = Other, ["ff"] = Other, ["ja"] = Other,
            };
        }
        """;

    [Test]
    public async Task Instance_bound_references_are_not_data()
    {
        var r = Snippets.Rewrite(InstanceBound);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(0).Because(r.Dump());
        await Assert.That(r.Catalog.Count(m => m.Category == "String" && m.Replacement == "\"\"")).IsEqualTo(27)
            .Because(r.Dump());
    }

    // A reference value under a computed key: the key is logic, so the table keeps its mutants.
    private const string ComputedKeys = """
        using System;
        using System.Collections.Generic;

        namespace Probe;

        public static class Rules
        {
            private static int Rule(int n) => n;

            public static Dictionary<string, Func<int, int>> Make(string prefix) => new()
            {
                [prefix + "az"] = Rule, [prefix + "bm"] = Rule, [prefix + "bo"] = Rule, [prefix + "en"] = Rule,
                [prefix + "de"] = Rule, [prefix + "nl"] = Rule, [prefix + "fr"] = Rule, [prefix + "ff"] = Rule,
                [prefix + "ja"] = Rule,
            };
        }
        """;

    [Test]
    public async Task Reference_values_under_computed_keys_are_not_data()
    {
        var r = Snippets.Rewrite(ComputedKeys);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(0).Because(r.Dump());
    }

    // A constant reached through a predefined type's keyword (`int.MaxValue`) is a reference too.
    private const string PredefinedReceivers = """
        using System.Collections.Generic;

        namespace Probe;

        public static class Limits
        {
            private static readonly Dictionary<string, int> Max = new()
            {
                { "i32", int.MaxValue }, { "i16", short.MaxValue }, { "u8", byte.MaxValue }, { "c", char.MaxValue },
                { "i8", sbyte.MaxValue }, { "u16", ushort.MaxValue }, { "min", int.MinValue }, { "s", short.MinValue },
                { "b", byte.MinValue },
            };

            public static int Of(string k) => Max.TryGetValue(k, out var v) ? v : -1;
        }
        """;

    [Test]
    public async Task Predefined_type_member_values_collapse()
    {
        var r = Snippets.Rewrite(PredefinedReceivers);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.Category == "String" && m.MethodName == ".cctor")).IsEmpty()
            .Because(r.Dump());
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

/// <summary>
/// #804: two table shapes from Starling. A tuple of data (<c>("AElig", 0xC6, null)</c>, the WHATWG
/// entity table's 2,231 entries) is the same record as <c>new Entry("AElig", 0xC6, null)</c>, and a keyed
/// entry whose value is a constant collection (<c>["flex"] = [PropertyId.FlexGrow, …]</c>) holds no
/// logic. Both collapse; the guards for computed keys, runtime values, directives and keys that declare or
/// assign a variable still keep the per-entry mutants, and a switch expression's arms are not a table.
/// </summary>
public class TupleAndConstantCollectionTableTests
{
    private const string Tables = """
        using System;
        using System.Collections.Generic;

        namespace Probe;

        public enum Prop { A, B, C, D, E, F, G, H, I, J }

        public static class Entities
        {
            private static readonly (string Name, int Cp1, int? Cp2)[] Table =
            [
                ("AElig", 0xC6, null), ("AMP", 0x26, null), ("Aacute", 0xC1, null), ("Abreve", 0x102, null),
                ("Acirc", 0xC2, null), ("Acy", 0x410, null), ("Afr", 0x1D504, null), ("NotEqualTilde", 0x2242, 0x338),
                ("minus", -1, null), (string.Empty, +0, null),
            ];

            public static int Count => Table.Length;
        }

        public static class Pairs
        {
            private static readonly (string, (int, string))[] Nested = new[]
            {
                ("a", (1, "x")), ("b", (2, "y")), ("c", (3, "z")), ("d", (4, "w")), ("e", (5, "v")),
                ("f", (6, "u")), ("g", (7, "t")), ("h", (8, "s")), ("i", (9, "r")),
            };

            private static readonly Dictionary<string, (int Lo, int Hi)> Ranges = new()
            {
                ["a"] = (1, 2), ["b"] = (3, 4), ["c"] = (5, 6), ["d"] = (7, 8), ["e"] = (9, 10),
                ["f"] = (11, 12), ["g"] = (13, 14), ["h"] = (15, 16), ["i"] = (17, 18),
            };

            public static int Count => Nested.Length + Ranges.Count;
        }

        public static class Shorthands
        {
            private const Prop Last = Prop.J;

            private static readonly Dictionary<string, Prop[]> Longhands = new(StringComparer.OrdinalIgnoreCase)
            {
                ["a"] = [Prop.A, Prop.B], ["b"] = [Prop.C], ["c"] = new[] { Prop.D, Prop.E },
                ["d"] = new Prop[] { Prop.F }, ["e"] = [], ["f"] = [Last], ["g"] = [Prop.G, Prop.H],
                ["h"] = [Prop.I], ["i"] = [Shorthands.Last],
            };

            private static readonly Dictionary<string, int[]> Codes = new()
            {
                { "a", [1, 2] }, { "b", new[] { 3 } }, { "c", new int[1] { 4 } }, { "d", [-5] }, { "e", [] },
                { "f", [int.MaxValue] }, { "g", [7, 8] }, { "h", [9] }, { "i", [10] },
            };

            public static int Count(string key) => Longhands.TryGetValue(key, out var v) ? v.Length : Codes[key].Length;
        }
        """;

    [Test]
    public async Task Tuple_and_constant_collection_tables_collapse_into_one_data_table_mutant_each()
    {
        var r = Snippets.Rewrite(Tables);
        await Snippets.AssertMutatedCompiles(r);
        foreach (var (type, tables) in new[] { ("Entities", 1), ("Pairs", 2), ("Shorthands", 2) })
        {
            await Assert.That(r.Catalog.Count(m => m.DeclaringType.EndsWith(type) && m.Category == "DataTable"))
                .IsEqualTo(tables).Because(r.Dump());
        }
        await Assert.That(r.Catalog.Where(m => m.MethodName == ".cctor" && m.Category != "DataTable")).IsEmpty()
            .Because(r.Dump());
    }

    [Test]
    public async Task Data_detail_restores_a_tuple_tables_entries_as_data()
    {
        var r = Snippets.Rewrite(Tables, dataDetail: true);
        await Snippets.AssertMutatedCompiles(r);
        var entities = r.Catalog.Where(m => m.DeclaringType.EndsWith("Entities") && m.Category == "String").ToList();
        await Assert.That(entities.Count).IsGreaterThanOrEqualTo(9).Because(r.Dump());
        await Assert.That(entities.Where(m => !m.Data)).IsEmpty().Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.MethodName == ".cctor" && m.Category == "String" && !m.Data))
            .IsEmpty().Because(r.Dump());
    }

    // A value that names only a type (`(Prop)0`, `default(Prop)`) names no member, so it takes any key as a
    // literal does; `Prop.A` under the same keys stays per-entry (Guarded's ComputedMember).
    private const string TypedConstants = """
        using System.Collections.Generic;

        namespace Probe;

        public enum Prop { A, B, C }

        public static class Tables
        {
            public static Dictionary<string, Prop> Cast(string prefix) => new()
            {
                [prefix + "a"] = (Prop)0, [prefix + "b"] = (Prop)1, [prefix + "c"] = (Prop)2,
                [prefix + "d"] = (Prop)0, [prefix + "e"] = (Prop)1, [prefix + "f"] = (Prop)2,
                [prefix + "g"] = (Prop)0, [prefix + "h"] = (Prop)1, [prefix + "i"] = (Prop)2,
            };

            public static Dictionary<string, Prop> Default(string prefix) => new()
            {
                [prefix + "a"] = default(Prop), [prefix + "b"] = default(Prop), [prefix + "c"] = default(Prop),
                [prefix + "d"] = default(Prop), [prefix + "e"] = default(Prop), [prefix + "f"] = default(Prop),
                [prefix + "g"] = default(Prop), [prefix + "h"] = default(Prop), [prefix + "i"] = default(Prop),
            };
        }
        """;

    [Test]
    public async Task Values_naming_only_a_type_take_any_key()
    {
        var r = Snippets.Rewrite(TypedConstants);
        await Snippets.AssertMutatedCompiles(r);
        foreach (var member in new[] { "Cast", "Default" })
        {
            await Assert.That(r.In(member).Count(m => m.Category == "DataTable")).IsEqualTo(1)
                .Because($"{member}\n{r.Dump()}");
        }
    }

    // Each of these is in a data context (a table factory) but holds something the collapse would hide.
    private const string Guarded = """
        using System.Collections.Generic;

        namespace Probe;

        public enum Prop { A, B, C, D, E, F, G, H, I, J }

        public record Keyword(string Text);

        public static class Tables
        {
            // A computed key: logic, even when the value is a constant collection.
            public static Dictionary<string, Prop[]> Computed(string prefix) => new()
            {
                [prefix + "a"] = [Prop.A], [prefix + "b"] = [Prop.B], [prefix + "c"] = [Prop.C],
                [prefix + "d"] = [Prop.D], [prefix + "e"] = [Prop.E], [prefix + "f"] = [Prop.F],
                [prefix + "g"] = [Prop.G], [prefix + "h"] = [Prop.H], [prefix + "i"] = [Prop.I],
            };

            // A computed key with an enum-member value: the key is logic, as under a reference value.
            public static Dictionary<string, Prop> ComputedMember(string prefix) => new()
            {
                [prefix + "a"] = Prop.A, [prefix + "b"] = Prop.B, [prefix + "c"] = Prop.C,
                [prefix + "d"] = Prop.D, [prefix + "e"] = Prop.E, [prefix + "f"] = Prop.F,
                [prefix + "g"] = Prop.G, [prefix + "h"] = Prop.H, [prefix + "i"] = Prop.I,
            };

            // A collection naming a parameter holds a runtime value.
            public static Dictionary<string, Prop[]> Runtime(Prop p) => new()
            {
                ["a"] = [p, Prop.A], ["b"] = [p], ["c"] = [p], ["d"] = [p], ["e"] = [p],
                ["f"] = [p], ["g"] = [p], ["h"] = [p], ["i"] = [p],
            };

            // A tuple holding a call runs logic.
            public static (string, int)[] Calls() =>
            [
                ("a", Code()), ("b", Code()), ("c", Code()), ("d", Code()), ("e", Code()),
                ("f", Code()), ("g", Code()), ("h", Code()), ("i", Code()),
            ];

            private static int Code() => 1;

            // A directive inside: the schema can't repeat it.
            public static (string, int)[] Conditional() =>
            [
                ("a", 1), ("b", 2), ("c", 3), ("d", 4), ("e", 5), ("f", 6), ("g", 7), ("h", 8), ("i", 9),
        #if NEVER
                ("z", 0),
        #endif
            ];

            // A key that declares a variable would be declared again in the one-entry arm.
            public static Dictionary<int, Prop[]> Declared() => new()
            {
                [Key(out var k)] = [Prop.A], [1] = [Prop.B], [2] = [Prop.C], [3] = [Prop.D], [4] = [Prop.E],
                [5] = [Prop.F], [6] = [Prop.G], [7] = [Prop.H], [8] = [Prop.I],
            };

            // A key that first-assigns an out parameter would leave it unassigned in the one-entry arm.
            public static Dictionary<int, (string, int)> Keyed(out int last) => new()
            {
                [0] = ("a", 0), [last = 1] = ("b", 1), [2] = ("c", 2), [3] = ("d", 3), [4] = ("e", 4),
                [5] = ("f", 5), [6] = ("g", 6), [7] = ("h", 7), [8] = ("i", 8),
            };

            private static int Key(out int k) => k = 0;

            // Not a table (#804 "Not this"): each arm is an initial value a test can pin.
            public static Keyword Initial(Prop p) => p switch
            {
                Prop.A => new Keyword("inline"), Prop.B => new Keyword("auto"), Prop.C => new Keyword("none"),
                Prop.D => new Keyword("normal"), Prop.E => new Keyword("static"), Prop.F => new Keyword("visible"),
                Prop.G => new Keyword("ltr"), Prop.H => new Keyword("start"), Prop.I => new Keyword("baseline"),
                _ => new Keyword("initial"),
            };
        }
        """;

    [Test]
    public async Task Guarded_shapes_keep_their_per_entry_mutants()
    {
        var r = Snippets.Rewrite(Guarded);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Recovery.Files.SelectMany(f => f.Losses)).IsEmpty().Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.Category == "DataTable")).IsEmpty().Because(r.Dump());
        foreach (var (member, strings) in new[]
        {
            ("Computed", 9),
            ("ComputedMember", 9),
            ("Runtime", 9),
            ("Calls", 9),
            ("Conditional", 9),
            ("Keyed", 9),
            ("Initial", 10),
        })
        {
            await Assert.That(r.In(member).Count(m => m.Category == "String")).IsEqualTo(strings)
                .Because($"{member}\n{r.Dump()}");
        }
    }
}
