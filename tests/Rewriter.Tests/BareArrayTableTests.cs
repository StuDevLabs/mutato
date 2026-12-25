using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// <c>string[] X = { … }</c> is <c>string[] X = new string[] { … }</c> with the creation left out, and gets the same
/// mutants: collapsed to one table mutant where that form is, element by element where it isn't. Each shape is written
/// once with a <c>§</c> where the creation goes, and rewritten both ways.
/// </summary>
public class BareArrayTableTests
{
    private const string Nine = """{ "a", "b", "c", "d", "e", "f", "g", "h", "i" }""";
    private const string Nulls = "{ null, null, null, null, null, null, null, null, null }";

    private const string Pairs = """
        { { "a", "b" }, { "c", "d" }, { "e", "f" }, { "g", "h" }, { "i", "j" }, { "k", "l" }, { "m", "n" },
          { "o", "p" }, { "q", "r" } }
        """;

    private static Rewritten Rewrite(string member, string creation, bool dataDetail = false) => Snippets.Rewrite($$"""
        using Words = string[];

        namespace Probe;

        public sealed record Entry(string Name, int Rank);

        public class Holder
        {
            {{member.Replace("§", creation)}}
        }
        """, dataDetail: dataDetail);

    // Everything the run reads off a mutant but where it is.
    private static List<string> Rows(Rewritten r) =>
        [.. r.Catalog.Select(m => string.Join(" | ", m.DeclaringType, m.MethodName, m.Category, m.Symbol, m.Replacement,
            m.Data, m.StaticInit, m.LazyInit, m.Owner))];

    public static IEnumerable<(string Member, string Creation, int Tables, int Strings)> Shapes() =>
    [
        ($"private static readonly string[] X = §{Nine};", "new string[] ", 1, 0),
        ($"private readonly string[] _x = §{Nine};", "new string[] ", 1, 0),
        ($"public static string[] X {{ get; }} = §{Nine};", "new string[] ", 1, 0),
        ($"public string[] X {{ get; set; }} = §{Nine};", "new string[] ", 1, 0),
        ("private static readonly byte[] X = §{ 1, 2, 3, 4, 5, 6, 7, 8, 9 };", "new byte[] ", 1, 0),
        ("""
            private static readonly Entry[] X = §{ new("a", 1), new("b", 2), new("c", 3), new("d", 4), new("e", 5),
                new("f", 6), new("g", 7), new("h", 8), new("i", 9) };
            """, "new Entry[] ", 1, 0),
        ($"private static readonly string[] X = §{Nine}, Y = §{Nine};", "new string[] ", 2, 0),
        // Nullable: the array, its elements, and both.
        ($"private static readonly string[]? X = §{Nine};", "new string[] ", 1, 0),
        ($"private static readonly string?[] X = §{Nine};", "new string?[] ", 1, 0),
        ($"private static readonly string[]?[]? X = §{Nulls};", "new string[]?[] ", 1, 0),
        // Jagged: an entry that is an array is no datum, so the outer array stays and each inner one is a table.
        ($"private static readonly string[][] X = §{{ new[] {Nine}, new[] {Nine} }};", "new string[][] ", 2, 0),
        ($"private static readonly string[]?[] X = §{Nulls};", "new string[]?[] ", 1, 0),
        ($"private static readonly string[,]?[] X = §{Nulls};", "new string[,]?[] ", 1, 0),
        // Multi-dimensional: every row is an initializer of its own, so nothing collapses.
        ($"private static readonly string[,] X = §{Pairs};", "new string[,] ", 0, 18),
        // A name for an array type.
        ($"private static readonly Words X = §{Nine};", "new string[] ", 1, 0),
        // A local array may be written to: no table, whether its type is spelled or not.
        ($"public int F() {{ string[] x = §{Nine}; return x.Length; }}", "new string[] ", 0, 9),
        ($"public static readonly Func<int> F = () => {{ string[] x = §{Nine}; return x.Length; }};",
            "new string[] ", 0, 9),
        // At the threshold, with a computed entry, and with a directive among the entries.
        ("""private static readonly string[] X = §{ "a", "b", "c", "d", "e", "f", "g", "h" };""", "new string[] ", 0, 8),
        ("""private static readonly string[] X = §{ "a", "b", "c", "d", "e", "f", "g", "h", "i".Trim() };""",
            "new string[] ", 0, 9),
        ("""
            private static readonly string[] X = §{ "a", "b", "c", "d", "e", "f", "g", "h", "i",
            #if NET
                "j",
            #endif
            };
            """, "new string[] ", 0, 10),
        // A directive before the array, or inside its type, is not repeated with it.
        ($"""
            private static readonly string[] X =
            #if NET
                §{Nine}
            #else
                §{Nulls}
            #endif
                ;
            """, "new string[] ", 1, 0),
    ];

    [Test]
    [MethodDataSource(nameof(Shapes))]
    public async Task A_bare_initializer_gets_the_mutants_of_the_creation_it_leaves_out(string member, string creation,
        int tables, int strings)
    {
        foreach (var detail in new[] { false, true })
        {
            var bare = Rewrite(member, "", detail);
            var spelled = Rewrite(member, creation, detail);

            await Snippets.AssertMutatedCompiles(bare);
            await Assert.That(Rows(bare)).IsEquivalentTo(Rows(spelled)).Because(bare.Dump() + "\n" + spelled.Dump());
            await Assert
                .That(bare.Catalog.Count(m => m.Category == "DataTable"))
                .IsEqualTo(tables)
                .Because(bare.Dump());
            await Assert.That(bare.Catalog.Count(m => m.Category == "String" && !m.Data)).IsEqualTo(strings)
                .Because(bare.Dump());
        }
    }

    [Test]
    public async Task A_type_split_by_a_directive_is_spelled_once_in_each_arm()
    {
        var r = Rewrite($"""
            private static readonly System.Collections.Generic.KeyValuePair<string,
            #if NET
                string
            #else
                object
            #endif
                >[] X = §;
            """, "{ new(\"a\", \"b\"), new(\"a\", \"b\"), new(\"a\", \"b\"), new(\"a\", \"b\"), new(\"a\", \"b\"), "
                + "new(\"a\", \"b\"), new(\"a\", \"b\"), new(\"a\", \"b\"), new(\"a\", \"b\") }");

        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(1).Because(r.Dump());
    }

    [Test]
    public async Task Data_detail_keeps_the_table_and_restores_its_entries_as_data()
    {
        var r = Rewrite($"private static readonly string[] X = {Nine};", "", dataDetail: true);

        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog.Count(m => m.Category == "String" && m.Data)).IsEqualTo(9).Because(r.Dump());
    }

    [Test]
    [NotInParallel(Activation.NotInParallelGroup)]
    public async Task The_mutant_leaves_the_first_entry_and_the_original_is_whole()
    {
        var r = Rewrite($$"""
            public string[] X { get; } = {{Nine}};
            public static string Joined() => string.Join(",", new Holder().X);
            """, "");
        var asm = r.LoadMutated();
        var table = r.Catalog.Single(m => m.Category == "DataTable");

        await Assert.That(Snippets.Call(asm, "Probe.Holder", "Joined")).IsEqualTo("a,b,c,d,e,f,g,h,i");
        await Assert.That(Activation.With(table.Id, () => Snippets.Call(asm, "Probe.Holder", "Joined"))).IsEqualTo("a");
    }
}
