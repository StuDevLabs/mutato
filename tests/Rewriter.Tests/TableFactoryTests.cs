namespace Rewriter.Tests;

/// <summary>
/// A member whose whole body returns a literal collection is a table factory: data, like a static
/// field initializer. Markdig's <c>EmojiMapping.GetDefaultEmojiShortcodeToUnicode()</c> is
/// <c>return new Dictionary&lt;string, string&gt;(1603) { { ":100:", "💯" }, … };</c>, and its two
/// factories made 3,348 per-entry String mutants, 32% of the run's catalog, each killed by the one
/// test that renders that emoji.
/// </summary>
public class TableFactoryTests
{
    private const string Factories = """
        using System;
        using System.Collections.Generic;

        namespace Probe;

        public class Tables
        {
            // A static method returning a dictionary built with Add-style entries and a capacity.
            public static IDictionary<string, string> Emojis()
            {
                return new Dictionary<string, string>(9)
                {
                    { ":a:", "1" }, { ":b:", "2" }, { ":c:", "3" }, { ":d:", "4" }, { ":e:", "5" },
                    { ":f:", "6" }, { ":g:", "7" }, { ":h:", "8" }, { ":i:", "9" },
                };
            }

            // An expression-bodied instance method returning an array.
            public string[] Names() => new[] { "a", "b", "c", "d", "e", "f", "g", "h", "i" };

            // An expression-bodied property returning a list.
            public static List<int> Ports => new List<int> { 1, 2, 3, 4, 5, 6, 7, 8, 9 };

            // A getter with a block body returning a target-typed new.
            public HashSet<string> Words
            {
                get { return new() { "a", "b", "c", "d", "e", "f", "g", "h", "i" }; }
            }

            // A local function returning a collection expression.
            public static int Count()
            {
                return Local().Length;

                static string[] Local() => ["a", "b", "c", "d", "e", "f", "g", "h", "i"];
            }
        }
        """;

    // Each shape keeps its per-element mutants: the table is not the member's whole body.
    private const string NotFactories = """
        using System;
        using System.Collections.Generic;

        namespace Probe;

        public sealed class Registry : IEnumerable<string>
        {
            public static readonly List<string> Seen = new();
            public void Add(string s) => Seen.Add(s);
            public IEnumerator<string> GetEnumerator() => Seen.GetEnumerator();
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        public class Logic
        {
            // Another statement runs before the return.
            public static string[] Prefixed(string p)
            {
                Console.WriteLine(p);
                return new[] { "a", "b", "c", "d", "e", "f", "g", "h", "i" };
            }

            // The table is indexed: the returned value is an element, not the table.
            public static string Name(int i) => new[] { "a", "b", "c", "d", "e", "f", "g", "h", "i" }[i];

            // A void body discards the collection: only its Add calls' side effects remain.
            public static void Register() => new Registry { "a", "b", "c", "d", "e", "f", "g", "h", "i" };

            // So does an async body with no result: a Task is not the collection.
            public static async System.Threading.Tasks.Task RegisterLater() =>
                new Registry { "a", "b", "c", "d", "e", "f", "g", "h", "i" };

            // A lambda is not a member: it may close over and run after anything.
            public static Func<string[]> Later() => () => new[] { "a", "b", "c", "d", "e", "f", "g", "h", "i" };
        }
        """;

    // Shapes the collapse must not lose: before, both kept the untouched table and recorded nothing.
    private const string Awkward = """
        namespace Probe;

        public class Tables
        {
            // `new[]` infers its element type from every entry: `new[] { 1 }` alone is int[], not long[].
            public static long[] Values() => new[] { 1, 2L, 3L, 4L, 5L, 6L, 7L, 8L, 9L };

            // A schema repeats its site per arm, and a directive inside it can't repeat.
            public static string[] Conditional() => new[]
            {
                "a", "b", "c", "d", "e", "f", "g", "h", "i",
        #if NEVER
                "z",
        #endif
            };

            // A key that assigns an out parameter: the one-entry table would never assign it.
            public static System.Collections.Generic.Dictionary<int, string> Keyed(out int last) => new()
            {
                [0] = "a", [last = 1] = "b", [2] = "c", [3] = "d", [4] = "e",
                [5] = "f", [6] = "g", [7] = "h", [8] = "i",
            };

            // A key that declares a variable: the one-entry arm would declare it a second time.
            public static System.Collections.Generic.Dictionary<int, string> Declared() => new()
            {
                [Key(out var k)] = "a", [1] = "b", [2] = "c", [3] = "d", [4] = "e",
                [5] = "f", [6] = "g", [7] = "h", [8] = "i",
            };

            private static int Key(out int k) => k = 0;

            // An entry typed by its array, not by itself: `new[] { new(1) }` alone has no type.
            public static Item[] Items() => new[]
            {
                new(1), default, new Item(3), new Item(4), new Item(5), new Item(6), new Item(7), new Item(8), new Item(9),
            };
        }

        public record Item(int Value);
        """;

    [Test]
    public async Task A_table_the_collapse_cannot_stand_in_for_keeps_a_mutant_for_its_data()
    {
        var r = Snippets.Rewrite(Awkward);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Recovery.Files.SelectMany(f => f.Losses)).IsEmpty().Because(r.Dump());
        // The collapse keeps an entry of the array's own type.
        var values = r.In("Values").Single(m => m.Category == "DataTable");
        await Assert.That(values.Replacement).IsNotNull();
        // A directive inside the table: no collapse, so each entry is a site of its own.
        await Assert.That(r.In("Conditional").Where(m => m.Category == "DataTable")).IsEmpty().Because(r.Dump());
        await Assert.That(r.In("Conditional").Count(m => m.Category == "String")).IsEqualTo(9).Because(r.Dump());
        await Assert.That(r.In("Keyed").Where(m => m.Category == "DataTable")).IsEmpty().Because(r.Dump());
        await Assert.That(r.In("Keyed").Count(m => m.Category == "String")).IsEqualTo(9).Because(r.Dump());
        await Assert.That(r.In("Items").Count(m => m.Category == "DataTable")).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.In("Declared").Where(m => m.Category == "DataTable")).IsEmpty().Because(r.Dump());
        await Assert.That(r.In("Declared").Count(m => m.Category == "String")).IsEqualTo(9).Because(r.Dump());
    }

    [Test]
    public async Task A_member_that_only_returns_a_literal_table_collapses_to_one_data_table_mutant()
    {
        var r = Snippets.Rewrite(Factories);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(5).Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.Category is "String" or "Literal")).IsEmpty().Because(r.Dump());
    }

    [Test]
    public async Task Data_detail_restores_a_factorys_entries_as_data()
    {
        var r = Snippets.Rewrite(Factories, dataDetail: true);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(5).Because(r.Dump());
        // Emojis' 18 strings, Names' 9 and Words' 9; the int and the collection-expression entries
        // only become String mutants when they are strings, so Local adds 9 and Ports none.
        await Assert.That(r.Catalog.Count(m => m.Category == "String" && m.Data)).IsEqualTo(45).Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.Category == "String" && !m.Data)).IsEmpty().Because(r.Dump());
    }

    [Test]
    public async Task A_table_that_is_not_the_members_whole_body_keeps_its_per_element_mutants()
    {
        var r = Snippets.Rewrite(NotFactories);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Where(m => m.Category == "DataTable")).IsEmpty().Because(r.Dump());
        foreach (var method in new[] { "Prefixed", "Name", "Register", "RegisterLater", "Later" })
        {
            await Assert
                .That(r.Catalog.Count(m => m.Category == "String" && m.MethodName == method))
                .IsEqualTo(9)
                .Because(method + ":\n" + r.Dump());
        }
    }
}
