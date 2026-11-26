namespace Rewriter.Tests;

/// <summary>
/// A long <c>||</c> chain of constant ranges on one operand is a data table (#613): two
/// DataTable mutants stand for it instead of a Comparison, Logical and Equality mutant per term.
/// Markdig's generated RFC 3454 bidi tables (23 and 293 ranges) gave 1,966 of its 3,124
/// survivors. A chain that is a condition rather than a table keeps its per-term mutants.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class RangeTableTests
{
    private static string Probe(string members) => $$"""
        using System;
        using System.Linq.Expressions;

        namespace Probe;

        public enum Kind { A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T }

        public sealed class Holder
        {
            public int Code;
            public int[] Codes = new int[1];
        }

        public static class Api
        {
            private const int Lo = 0x10, Hi = 0x12;
            private static readonly int NotConst = 0x40;
            private static int Next() => 0;

        {{members}}
        }
        """;

    // Nine ranges (one past the threshold), then two points: the shape of Markdig's tables.
    private const string Table = """
            public static bool IsRtl(int c)
            {
                return c >= 0x05D0 && c <= 0x05EA ||
                       c >= 0x05F0 && c <= 0x05F4 ||
                       c >= 0x0621 && c <= 0x063A ||
                       c >= 0x0640 && c <= 0x064A ||
                       c >= 0x066D && c <= 0x066F ||
                       c >= 0x0671 && c <= 0x06D5 ||
                       c >= 0x06E5 && c <= 0x06E6 ||
                       c >= 0x06FA && c <= 0x06FE ||
                       c >= 0x0700 && c <= 0x070D ||
                       c == 0x05BE || c == 0x05C0;
            }
        """;

    private static IEnumerable<Mutant> Tables(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "DataTable");

    [Test]
    public async Task A_long_chain_of_constant_ranges_is_two_data_table_mutants()
    {
        var r = Snippets.Rewrite(Probe(Table));
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Tables(r, "IsRtl").Select(m => m.Symbol)).IsEquivalentTo(new[]
        {
            "range table (9 ranges, 2 values) -> (1 entry)",
            "range table (9 ranges, 2 values) -> true",
        }).Because(r.Dump());
        await Assert.That(r.In("IsRtl").Where(m => m.Category is "Comparison" or "Logical" or "Equality"))
            .IsEmpty().Because(r.Dump());
        await Assert.That(Tables(r, "IsRtl").Select(m => m.Replacement))
            .IsEquivalentTo(new[] { "c >= 0x05D0 && c <= 0x05EA", "true" });
    }

    [Test]
    public async Task The_two_mutants_gut_the_table_and_admit_every_value()
    {
        var r = Snippets.Rewrite(Probe(Table));
        var asm = r.LoadMutated();
        var gutted = Tables(r, "IsRtl").Single(m => m.Symbol.EndsWith("(1 entry)")).Id;
        var everything = Tables(r, "IsRtl").Single(m => m.Symbol.EndsWith("true")).Id;

        bool IsRtl(int c) => (bool)Snippets.Call(asm, "Probe.Api", "IsRtl", c)!;

        await Assert.That(IsRtl(0x05D0) && IsRtl(0x0700) && IsRtl(0x05C0) && !IsRtl(0x61)).IsTrue();
        await Assert.That(Activation.With(gutted, () => IsRtl(0x05D0))).IsTrue();
        await Assert.That(Activation.With(gutted, () => IsRtl(0x0700))).IsFalse();
        await Assert.That(Activation.With(gutted, () => IsRtl(0x05C0))).IsFalse();
        await Assert.That(Activation.With(everything, () => IsRtl(0x61))).IsTrue();
    }

    [Test]
    public async Task Data_detail_restores_the_per_term_mutants_as_data()
    {
        var r = Snippets.Rewrite(Probe(Table), dataDetail: true);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Tables(r, "IsRtl").Count(m => !m.Data)).IsEqualTo(2).Because(r.Dump());
        var terms = r.In("IsRtl").Where(m => m.Category is "Comparison" or "Logical" or "Equality").ToList();
        // per range: >= and <= each with two Comparison swaps and one && -> ||; per ||: || -> &&;
        // per point: == -> !=
        await Assert.That(terms.Count).IsEqualTo(9 * 5 + 10 + 2).Because(r.Dump());
        await Assert.That(terms.All(m => m.Data)).IsTrue().Because(r.Dump());
    }

    // Every spelling of a range the rule accepts, in one table: `>`/`<`, the constant on the
    // left, the upper bound first, parentheses, char, named-const and enum bounds.
    [Test]
    [Arguments("chars", "char c", "(c >= 'a' && c <= 'b')", "c > 'c' && c < 'f'", "'g' <= c && c <= 'h'",
        "c <= 'j' && c >= 'i'", "'k' < c && 'm' > c")]
    [Arguments("named consts", "int c", "c >= Lo && c <= Hi", "c >= Hi + 1 && c <= Hi + 2", "(c > 0x20) && (c < 0x30)",
        "c >= 0x31 && c <= 0x32", "c >= (int)'A' && c <= (int)'B'")]
    [Arguments("enums", "Kind c", "c >= Kind.A && c <= Kind.B", "c > Kind.C && c < Kind.E", "Kind.F <= c && c <= Kind.G",
        "c >= Kind.H && c <= Kind.H", "c >= Kind.J && c <= Kind.K")]
    [Arguments("a field operand", "Holder h", "h.Code >= 1 && h.Code <= 2", "h.Code >= 3 && h.Code <= 4",
        "h.Code >= 5 && h.Code <= 6", "h.Code >= 7 && h.Code <= 8", "h.Code >= 9 && h.Code <= 10")]
    [Arguments("a constant-index operand", "Holder h", "h.Codes[0] >= 1 && h.Codes[0] <= 2",
        "h.Codes[0] >= 3 && h.Codes[0] <= 4", "h.Codes[0] >= 5 && h.Codes[0] <= 6", "h.Codes[0] >= 7 && h.Codes[0] <= 8",
        "h.Codes[0] >= 9 && h.Codes[0] <= 10")]
    public async Task Every_spelling_of_a_range_counts(string _, string parameter, string r1, string r2, string r3,
        string r4, string r5)
    {
        // nine ranges: the five spellings, then the first four again
        var chain = string.Join(" || ", new[] { r1, r2, r3, r4, r5, r1, r2, r3, r4 });
        var r = Snippets.Rewrite(Probe($"public static bool In({parameter}) => {chain};"));
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Tables(r, "In").Select(m => m.Symbol)).IsEquivalentTo(new[]
        {
            "range table (9 ranges) -> (1 entry)",
            "range table (9 ranges) -> true",
        }).Because(r.Dump());
    }

    // Nine ranges each, but one term or one bound keeps the chain a condition: it mutates term by
    // term as before.
    [Test]
    [Arguments("a second operand", "c >= 1 && c <= 2 || d >= 3 && d <= 4")]
    [Arguments("a bound that is not constant", "c >= 1 && c <= NotConst")]
    [Arguments("two lower bounds", "c >= 1 && c >= 2")]
    [Arguments("three conjuncts", "c >= 1 && c <= 2 && d == 0")]
    [Arguments("an || nested under the &&", "c >= 1 && (c <= 2 || c == 5)")]
    [Arguments("a call term", "Next() == c")]
    [Arguments("a != term", "c != 7")]
    [Arguments("a bool term", "d == 0 && c >= 1")]
    public async Task A_chain_with_a_term_that_is_not_a_range_mutates_per_term(string _, string odd)
    {
        var ranges = Enumerable.Range(0, 9).Select(i => $"c >= {i * 10} && c <= {i * 10 + 5}");
        var chain = string.Join(" || ", ranges.Append($"({odd})"));
        var r = Snippets.Rewrite(Probe($"public static bool In(int c, int d) => {chain};"));
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Tables(r, "In")).IsEmpty().Because(r.Dump());
        await Assert.That(r.In("In").Count(m => m.Category == "Comparison")).IsGreaterThanOrEqualTo(36);
    }

    // Comparisons whose user-defined operators return a Truth (with operator true/false, & and |) make a
    // || chain of type Truth, not bool: a `-> true` arm would not convert, so it stays per term.
    [Test]
    public async Task A_chain_that_is_not_a_bool_is_not_a_table()
    {
        var chain = string.Join(" || ", Enumerable.Range(0, 9).Select(i => $"v >= {i * 10} && v <= {i * 10 + 5}"));
        var r = Snippets.Rewrite($$"""
            namespace Probe;

            public readonly struct Truth
            {
                private readonly bool _b;
                public Truth(bool b) => _b = b;
                public static bool operator true(Truth t) => t._b;
                public static bool operator false(Truth t) => !t._b;
                public static Truth operator &(Truth a, Truth b) => new(a._b && b._b);
                public static Truth operator |(Truth a, Truth b) => new(a._b || b._b);
            }

            public readonly struct Val
            {
                public readonly int N;
                public Val(int n) => N = n;
                public static Truth operator >=(Val a, int b) => new(a.N >= b);
                public static Truth operator <=(Val a, int b) => new(a.N <= b);
                public static Truth operator >(Val a, int b) => new(a.N > b);
                public static Truth operator <(Val a, int b) => new(a.N < b);
            }

            public static class Api
            {
                public static Truth In(Val v) => {{chain}};
            }
            """);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Tables(r, "In")).IsEmpty().Because(r.Dump());
    }

    // `-> true` would skip the call, and each term makes its own.
    [Test]
    public async Task A_chain_on_a_call_is_not_a_table()
    {
        var chain = string.Join(
            " || ",
            Enumerable.Range(0, 9).Select(i => $"Next() >= {i * 10} && Next() <= {i * 10 + 5}"));
        var r = Snippets.Rewrite(Probe($"public static bool In() => {chain};"));
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Tables(r, "In")).IsEmpty().Because(r.Dump());
    }

    [Test]
    public async Task Eight_ranges_are_a_condition_nine_are_a_table()
    {
        static string Chain(int n) => string.Join(" || ",
            Enumerable.Range(0, n).Select(i => $"c >= {i * 10} && c <= {i * 10 + 5}").Append("c == 999"));

        var r = Snippets.Rewrite(Probe($"""
            public static bool Eight(int c) => {Chain(8)};
            public static bool Nine(int c) => {Chain(9)};
            """));
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Tables(r, "Eight")).IsEmpty().Because(r.Dump());
        await Assert.That(r.In("Eight").Count(m => m.Category == "Comparison")).IsEqualTo(8 * 4);
        await Assert.That(Tables(r, "Nine").Count()).IsEqualTo(2).Because(r.Dump());
    }

    [Test]
    public async Task Points_alone_are_not_a_range_table()
    {
        var chain = string.Join(" || ", Enumerable.Range(0, 20).Select(i => $"c == {i * 3}"));
        var r = Snippets.Rewrite(Probe($"public static bool In(int c) => {chain};"));
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Tables(r, "In")).IsEmpty().Because(r.Dump());
        await Assert.That(r.In("In").Count(m => m.Category == "Equality")).IsEqualTo(20);
    }

    // The table is the whole || chain: one inside a larger condition is collapsed on its own,
    // and the && around it keeps its mutant.
    [Test]
    public async Task A_table_inside_a_condition_collapses_alone()
    {
        var chain = string.Join(" || ", Enumerable.Range(0, 9).Select(i => $"c >= {i * 10} && c <= {i * 10 + 5}"));
        var r = Snippets.Rewrite(Probe($"public static bool In(int c, bool on) => on && ({chain});"));
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Tables(r, "In").Count()).IsEqualTo(2).Because(r.Dump());
        await Assert.That(r.In("In").Where(m => m.Category == "Logical").Select(m => m.Symbol))
            .IsEquivalentTo(new[] { "&&  ->  ||" }).Because(r.Dump());
    }

    // A chain in an expression tree, and one with an #if inside it, get no collapse: the first
    // can't hold a schema, the second can't repeat its directive. The second keeps the per-term
    // mutants that don't straddle the directive.
    [Test]
    public async Task Expression_trees_and_directives_get_no_collapse()
    {
        var chain = string.Join(" || ", Enumerable.Range(0, 9).Select(i => $"c >= {i * 10} && c <= {i * 10 + 5}"));
        var r = Snippets.Rewrite(Probe($$"""
            public static Expression<Func<int, bool>> Tree() => c => {{chain}};
            public static bool Split(int c)
            {
                return c >= 1000 && c <= 1005 ||
            #if DEBUG
                    c == 2000 ||
            #endif
                    {{chain}};
            }
            """));
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "DataTable")).IsEmpty().Because(r.Dump());
        await Assert.That(r.In("Tree").Where(m => m.Category is "Comparison" or "Logical")).IsEmpty().Because(r.Dump());
        await Assert.That(r.In("Split").Count(m => m.Category == "Comparison")).IsEqualTo(10 * 4).Because(r.Dump());
    }
}
