using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// Linq unwrap (roadmap tranche 2 row 6, category <c>LinqUnwrap</c>, behind
/// <c>--linq-unwrap</c>): <c>xs.Where(p)</c>, <c>xs.Distinct()</c> and <c>xs.Reverse()</c> become
/// <c>xs</c>. Only <c>System.Linq.Enumerable</c>'s own extension, and only where the receiver's
/// static type is the call's result type, so the site keeps its type. What is pinned here:
///
/// 1. <b>It is closed by default.</b>
/// 2. <b>Each positive shape</b> emits one row, its replacement the receiver.
/// 3. <b>The refusals compile.</b> A <c>List&lt;T&gt;</c>, array, string or
///    <c>IOrderedEnumerable</c> receiver, <c>Queryable.Where</c>, <c>List&lt;T&gt;.Reverse()</c>,
///    <c>MemoryExtensions.Reverse</c> and <c>Array.Reverse</c> are compiled with the gate open,
///    not argued.
/// 4. <b>An activated Where returns the unfiltered sequence.</b>
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class LinqUnwrapTests
{
    private const string Unwraps = """
        namespace Probe;

        public static class Api
        {
            public static int[] Positives(IEnumerable<int> xs) => xs.Where(x => x > 0).ToArray();
            public static int[] Evens(IEnumerable<int> xs) => xs.Where((x, i) => i % 2 == 0).ToArray();
            public static int[] Unique(IEnumerable<int> xs) => xs.Distinct().ToArray();
            public static string[] UniqueIgnoringCase(IEnumerable<string> xs) =>
                xs.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            public static int[] Backwards(IEnumerable<int> xs) => xs.Reverse().ToArray();

            // a chain: each call is its own site, the outer one unwrapped to the inner
            public static IEnumerable<int> Chain(IEnumerable<int> xs) => xs.Where(x => x > 0).Distinct();

            // a variable declared inside the lambda is the lambda's own
            public static int[] Parsed(IEnumerable<string> xs) =>
                xs.Where(s => int.TryParse(s, out var n) && n > 0).Select(int.Parse).ToArray();

            // a Select's result is an IEnumerable<T> too
            public static int[] Lengths(IEnumerable<string> xs) => xs.Select(s => s.Length).Where(n => n > 1).ToArray();
        }
        """;

    // Shapes the operator must NOT touch, each compiled with the gate open.
    private const string NotUnwrapped = """
        using System.Linq.Expressions;

        namespace Probe;

        public sealed class Sieve
        {
            public Sieve Where(Func<int, bool> p) => this;
        }

        public static class Refused
        {
            // the receiver's type is not the result's
            public static int[] FromList(List<int> xs) => xs.Where(x => x > 0).ToArray();
            public static int[] FromArray(int[] xs) => xs.Where(x => x > 0).ToArray();
        public static int[] UniqueArray(int[] xs) => xs.Distinct().ToArray();
            public static int[] ArrayBackwards(int[] xs) => xs.Reverse().ToArray();
            public static int[] Ordered(IEnumerable<int> xs) => xs.OrderBy(x => x).Where(x => x > 0).ToArray();
            public static char[] Letters(string s) => s.Distinct().ToArray();
        public static char[] Backwards(string s) => s.Reverse().ToArray();

            // Queryable.Where, not Enumerable's
            public static int[] Queried(IQueryable<int> q) => q.Where(x => x > 0).ToArray();

            // List<T>.Reverse() is a void instance method; MemoryExtensions.Reverse a void on a span;
            // Array.Reverse a static
            public static List<int> InPlace(List<int> xs) { xs.Reverse(); return xs; }
            public static int SpanReversed(int[] xs) { Span<int> s = xs; s.Reverse(); return s[0]; }
            public static int[] ArrayReversed(int[] xs) { Array.Reverse(xs); return xs; }

            // the static spelling, a user look-alike, a ?. chain, a discarded result
            public static int[] Spelled(IEnumerable<int> xs) => Enumerable.Where(xs, x => x > 0).ToArray();
            public static Sieve Sifted(Sieve s) => s.Where(x => x > 0);
            public static int[]? Maybe(IEnumerable<int>? xs) => xs?.Where(x => x > 0).ToArray();
            public static int[]? MaybeChained(IEnumerable<int>? xs) => xs?.Select(x => x).Where(x => x > 0).ToArray();
            public static void Dropped(IEnumerable<int> xs) { xs.Distinct(); }

            // a variable declared in an argument outside any lambda would be declared in one arm only
            public static int Declared(IEnumerable<int> xs) => xs.Where(Make(out var k)).Count() + k;
            private static Func<int, bool> Make(out int k) { k = 1; return x => x > 1; }

            // an outer local the argument first assigns would be unassigned in the unwrap arm (CS0165)
            public static int Assigned(IEnumerable<int> xs)
            {
                int k;
                var ys = xs.Where(Make(out k));
                return ys.Count() + k;
            }

            // an expression tree
            public static Expression<Func<IEnumerable<int>, IEnumerable<int>>> Tree() => xs => xs.Where(x => x > 0);
        }
        """;

    private static IEnumerable<CatalogMutant> Unwrapped(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "LinqUnwrap");

    [Test]
    public async Task Emits_nothing_unless_the_gate_is_open()
    {
        var closed = Snippets.Rewrite(Unwraps);
        await Assert.That(closed.Catalog.Where(m => m.Category == "LinqUnwrap")).IsEmpty()
            .Because($"a gated row must never turn itself on (#191)\n{closed.Dump()}");

        var open = Snippets.Rewrite(Unwraps, gated: [GatedOperator.LinqUnwrap]);
        await Assert.That(open.Catalog.Where(m => m.Category == "LinqUnwrap")).IsNotEmpty();
    }

    [Test]
    public async Task Unwraps_each_call_to_its_receiver()
    {
        var r = Snippets.Rewrite(Unwraps, gated: [GatedOperator.LinqUnwrap]);
        await Snippets.AssertMutatedCompiles(r);

        async Task Expect(string method, params (string Symbol, string Replacement)[] rows) =>
            await Assert.That(Unwrapped(r, method).Select(m => (m.Symbol, m.Replacement)).Order().ToArray())
                .IsEquivalentTo(rows.Order().ToArray()).Because(r.Dump());

        await Expect("Positives", ("unwrap Where()", "xs"));
        await Expect("Evens", ("unwrap Where()", "xs"));
        await Expect("Unique", ("unwrap Distinct()", "xs"));
        await Expect("UniqueIgnoringCase", ("unwrap Distinct()", "xs"));
        await Expect("Backwards", ("unwrap Reverse()", "xs"));
        await Expect("Chain", ("unwrap Where()", "xs"), ("unwrap Distinct()", "xs.Where(x => x > 0)"));
        await Expect("Parsed", ("unwrap Where()", "xs"));
        await Expect("Lengths", ("unwrap Where()", "xs.Select(s => s.Length)"));
    }

    [Test]
    public async Task Leaves_alone_every_call_whose_receiver_is_not_the_result()
    {
        var r = Snippets.Rewrite(NotUnwrapped, gated: [GatedOperator.LinqUnwrap]);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "LinqUnwrap")).IsEmpty()
            .Because($"every call here is refused\n{r.Dump()}");
    }

    [Test]
    public async Task The_shipped_rows_do_not_move_when_the_gate_opens()
    {
        static string[] Rows(IEnumerable<CatalogMutant> ms) => ms
            .Select(m => $"{m.MethodName} {m.Category} {m.Symbol} {m.StartLine}:{m.StartColumn} {m.Replacement}")
            .Order().ToArray();

        foreach (var source in new[] { Unwraps, NotUnwrapped })
        {
            var closed = Snippets.Rewrite(source);
            var open = Snippets.Rewrite(source, gated: [GatedOperator.LinqUnwrap]);
            await Assert.That(Rows(open.Catalog.Where(m => m.Category != "LinqUnwrap"))).IsEquivalentTo(
                Rows(closed.Catalog));
        }
    }

    [Test]
    public async Task An_activated_Where_returns_the_unfiltered_sequence()
    {
        var r = Snippets.Rewrite(Unwraps, gated: [GatedOperator.LinqUnwrap]);
        var asm = r.LoadMutated();
        var id = Unwrapped(r, "Positives").Single().Id;

        int[] Run() => (int[])Snippets.Call(asm, "Probe.Api", "Positives", new[] { -1, 2, -3, 4 })!;

        await Assert.That(Run()).IsEquivalentTo(new[] { 2, 4 });
        await Assert.That(Activation.With(id, Run)).IsEquivalentTo(new[] { -1, 2, -3, 4 });
    }
}
