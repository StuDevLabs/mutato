namespace Rewriter.Tests;

/// <summary>
/// The rewriter tags every mutant in a table written one call at a time, more than eight calls of one method in a row
/// with fixed values only, so the reports can fold the table's survivors into one row. The mutants themselves are the
/// same ones as without the tag.
/// </summary>
public class RepeatedCallIdiomTests
{
    private static string Table(string row, int rows, string between = "") => $$"""
        #nullable disable
        using System;
        using System.Collections.Generic;
        namespace Probe;

        public static class Names<T> { public static readonly Dictionary<string, int> Shared = new(); }

        public class Mapper
        {
            private readonly Dictionary<string, int> _names = new();
            private int _n;
            private static Type _current = typeof(Uri);
            private static Type Next { get; set; } = typeof(Uri);
            private static readonly Type _fixed = typeof(Uri);
            private string Resolve(object o) => "";
            private void Map(string name, Type type, bool many) { _names[name] = many ? 1 : 2; }
            private void Map(string name, Func<object, string> type, bool many) { _names[name] = many ? 1 : 2; }
            private void Of<T>(string name) { _names[name] = 1; }

            public void Fill(int count)
            {
                _n = count + 1;
        {{string.Join("\n", Enumerable.Range(0, rows).Select(i => i == rows / 2 ? between + row : row))}}
            }
        }
        """;

    // One entry per table, and null for the mutants outside any: the method, without where the table starts.
    private static List<string?> Idioms(Rewritten r) =>
        [.. r.In("Fill").Select(m => m.Idiom).Distinct().Select(i => i?.Split(':')[^1])];

    [Test]
    [Arguments("""Map("URL", typeof(Uri), false);""", "Map")]
    [Arguments("""Map("STATUS", Resolve, true);""", "Map")]
    [Arguments("""this.Map("URL", typeof(Uri), false);""", "Map")]
    [Arguments("""Of<Uri>("URL");""", "Of")]
    [Arguments("""Map("URL", _fixed, false);""", "Map")]
    [Arguments("""_names.TryAdd("URL", 1 << 2);""", "_names.TryAdd")]
    [Arguments("""this._names.TryAdd("URL", 1 << 2);""", "this._names.TryAdd")]
    public async Task Rows_of_fixed_values_are_one_table(string row, string callee)
    {
        var r = Snippets.Rewrite(Table(row, 9));
        await Snippets.AssertMutatedCompiles(r);

        // `count + 1` before the table is no part of it.
        await Assert.That(Idioms(r)).IsEquivalentTo(new[] { null, callee }).Because(r.Dump());
        await Assert.That(r.In("Fill").Count(m => m.Idiom is not null)).IsGreaterThanOrEqualTo(9).Because(r.Dump());
    }

    [Test]
    public async Task A_short_run_or_a_computed_value_is_no_table()
    {
        const string row = """Map("URL", typeof(Uri), false);""";

        await Assert.That(Idioms(Snippets.Rewrite(Table(row, 8)))).IsEquivalentTo(new string?[] { null });
        await Assert.That(Idioms(Snippets.Rewrite(Table("""Map("URL", typeof(Uri), count > 1);""", 12))))
            .IsEquivalentTo(new string?[] { null });
        await Assert.That(Idioms(Snippets.Rewrite(Table("""Map("URL", x => "a", false);""", 12))))
            .IsEquivalentTo(new string?[] { null });
        // A static the calls can change between rows.
        await Assert.That(Idioms(Snippets.Rewrite(Table("""Map("URL", _current, false);""", 12))))
            .IsEquivalentTo(new string?[] { null });
        await Assert.That(Idioms(Snippets.Rewrite(Table("""Map("URL", Next, false);""", 12))))
            .IsEquivalentTo(new string?[] { null });
        // Two receivers in turn.
        await Assert.That(Idioms(Snippets.Rewrite(Table(
            """Names<int>.Shared.TryAdd("URL", 1); Names<long>.Shared.TryAdd("URL", 1);""", 12))))
            .IsEquivalentTo(new string?[] { null });
        await Assert.That(Idioms(Snippets.Rewrite(Table(
            """_names.TryAdd("URL", 1); this._names.TryAdd("URL", 1);""", 12))))
            .IsEquivalentTo(new string?[] { null });
        // Another statement in the middle leaves two short runs.
        await Assert.That(Idioms(Snippets.Rewrite(Table(row, 12, "_n++;\n")))).IsEquivalentTo(new string?[] { null });
    }

    [Test]
    public async Task Two_tables_of_one_block_stay_apart()
    {
        const string row = """Map("URL", typeof(Uri), false);""";
        var r = Snippets.Rewrite(Table(row, 20, "_n++;\n"));
        await Assert.That(Idioms(r)).IsEquivalentTo(new[] { null, "Map", "Map" }).Because(r.Dump());

        // On one line too.
        var line = Snippets.Rewrite(Table(row, 20, "_n++; ").Replace(row + "\n", row + " "));
        await Assert.That(Idioms(line)).IsEquivalentTo(new[] { null, "Map", "Map" }).Because(line.Dump());
    }
}
