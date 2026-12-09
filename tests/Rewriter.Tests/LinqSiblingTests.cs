using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// The extended Linq siblings (roadmap tranche 2 row 5): <c>MaxBy↔MinBy</c>,
/// <c>Order↔OrderDescending</c>, <c>SkipLast↔TakeLast</c>, <c>Append↔Prepend</c>,
/// <c>Union↔Intersect</c>, <c>Concat↔Except</c> and <c>Count→Sum</c>, reported under the
/// shipped <c>Linq</c> category, default-on (docs/wayfinder/LINQ-ROWS.md). What
/// is pinned here:
///
/// 1. <b>The rows are added beside the shipped table, not into it</b>: every shipped Linq row
///    emits unchanged.
/// 2. <b>Every swap is bound before it is offered.</b> Arity is not a proof for these rows:
///    <c>Count(pred)</c> and <c>Sum(selector)</c> share an arity and never a delegate type,
///    <c>Count()</c> over longs has a <c>Sum()</c> that returns long, and on an
///    <c>ImmutableHashSet</c> the swapped name binds to an instance method. Each refusal is
///    compiled, not argued.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class LinqSiblingTests
{
    private const string Swaps = """
        namespace Probe;

        public sealed record P(string Name, int Age);

        public static class Api
        {
            public static P? Oldest(IEnumerable<P> ps) => ps.MaxBy(p => p.Age);
            public static P? Youngest(IEnumerable<P> ps) => ps.MinBy(p => p.Age);
            public static P? OldestBy(IEnumerable<P> ps, IComparer<int> c) => ps.MaxBy(p => p.Age, c);
            public static int[] Sorted(IEnumerable<int> xs) => xs.Order().ToArray();
            public static int[] SortedDown(IEnumerable<int> xs) => xs.OrderDescending().ToArray();
            public static int[] AllButLast(IEnumerable<int> xs) => xs.SkipLast(1).ToArray();
            public static int[] LastTwo(IEnumerable<int> xs) => xs.TakeLast(2).ToArray();
            public static int[] Appended(IEnumerable<int> xs) => xs.Append(0).ToArray();
            public static int[] Prepended(IEnumerable<int> xs) => xs.Prepend(0).ToArray();
            public static int[] Joined(IEnumerable<int> a, IEnumerable<int> b) => a.Union(b).ToArray();
            public static string[] JoinedIgnoringCase(IEnumerable<string> a, IEnumerable<string> b) =>
                a.Union(b, StringComparer.OrdinalIgnoreCase).ToArray();
            public static int[] Common(IEnumerable<int> a, IEnumerable<int> b) => a.Intersect(b).ToArray();
            public static int[] Chained(IEnumerable<int> a, IEnumerable<int> b) => a.Concat(b).ToArray();
            public static int[] Without(IEnumerable<int> a, IEnumerable<int> b) => a.Except(b).ToArray();
            public static int Tally(IEnumerable<int> xs) => xs.Count();
            public static int TallyList(List<int> xs) => xs.Count();

            // the swapped call's value feeds a var local: the type must not move
            public static string Described(IEnumerable<int> xs)
            {
                var n = xs.Count();
                return Render(n);
            }

            private static string Render(int n) => "n=" + n;

            // bound where it stands, inside a lambda whose parameter type is inferred
            public static int[][] Nested(IEnumerable<int[]> xss, int[] tail) =>
                xss.Select(xs => xs.Concat(tail).ToArray()).ToArray();
        }
        """;

    // Shapes the new rows must NOT touch, each compiled with the gate open.
    private const string NotSwapped = """
        using System.Collections.Immutable;

        namespace Probe;

        public sealed class Bag
        {
            private readonly List<int> _items = new();
            public Bag Append(int x) { _items.Add(x); return this; }
            public Bag Prepend(int x) { _items.Insert(0, x); return this; }
        }

        public static class Refused
        {
            // Count(pred) -> Sum(pred): Sum has no overload taking a bool-returning selector
            public static int Matching(IEnumerable<int> xs) => xs.Count(x => x > 0);

            // Count() over a sequence Sum has no overload for
            public static int Names(IEnumerable<string> xs) => xs.Count();

            // Count() over longs or nullable ints: Sum() exists but returns long / int?
            public static int Longs(IEnumerable<long> xs) => xs.Count();
            public static int Nullables(IEnumerable<int?> xs) => xs.Count();

            // Except(a, b, comparer) has no three-argument Concat
            public static int[] WithoutIgnoring(IEnumerable<string> a, IEnumerable<string> b) =>
                a.Except(b, StringComparer.Ordinal).Select(s => s.Length).ToArray();

            // Enumerable.Concat on an ImmutableHashSet: the swapped name binds to the set's own
            // instance Except, a different method with a different return type
            public static int Chained(ImmutableHashSet<int> set, IEnumerable<int> xs) => set.Concat(xs).Sum();

            // the set's own Union / Intersect are instance methods, not Enumerable's
            public static int Joined(ImmutableHashSet<int> set, IEnumerable<int> xs) => set.Union(xs).Count;

            // a user-defined look-alike
            public static Bag Built(Bag b) => b.Append(1);

            // a variable declared in an argument would be declared in both arms (CS0128)
            public static int Declared(IEnumerable<int> xs) => xs.Append(Read(out var n)).Sum() + n;
            private static int Read(out int n) { n = 1; return 2; }

            // inside a ?. chain, and discarded
            public static int[]? Maybe(List<int>? xs) => xs?.ToList().Append(1).ToArray();
            public static void Dropped(IEnumerable<int> xs) { xs.Append(1); }
        }
        """;

    private static IEnumerable<CatalogMutant> Linq(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "Linq");

    private static readonly string[] NewNames =
        ["MaxBy", "MinBy", "Order", "OrderDescending", "SkipLast", "TakeLast", "Append", "Prepend",
         "Union", "Intersect", "Concat", "Except", "Count"];

    private static bool IsNewRow(CatalogMutant m) =>
        m.Category == "Linq" && NewNames.Any(n => m.Symbol.StartsWith(n + "() -> ", StringComparison.Ordinal));

    [Test]
    public async Task Swaps_each_new_pair_with_its_sibling()
    {
        var r = Snippets.Rewrite(Swaps);
        await Snippets.AssertMutatedCompiles(r);

        async Task Expect(string method, string symbol, string replacement)
        {
            var rows = Linq(r, method).Select(m => (m.Symbol, m.Replacement)).ToArray();
            await Assert.That(rows).IsEquivalentTo(new[] { (symbol, replacement) }).Because(r.Dump());
        }

        await Expect("Oldest", "MaxBy() -> MinBy()", "ps.MinBy(p => p.Age)");
        await Expect("Youngest", "MinBy() -> MaxBy()", "ps.MaxBy(p => p.Age)");
        await Expect("OldestBy", "MaxBy() -> MinBy()", "ps.MinBy(p => p.Age, c)");
        await Expect("Sorted", "Order() -> OrderDescending()", "xs.OrderDescending()");
        await Expect("SortedDown", "OrderDescending() -> Order()", "xs.Order()");
        await Expect("AllButLast", "SkipLast() -> TakeLast()", "xs.TakeLast(1)");
        await Expect("LastTwo", "TakeLast() -> SkipLast()", "xs.SkipLast(2)");
        await Expect("Appended", "Append() -> Prepend()", "xs.Prepend(0)");
        await Expect("Prepended", "Prepend() -> Append()", "xs.Append(0)");
        await Expect("Joined", "Union() -> Intersect()", "a.Intersect(b)");
        await Expect(
            "JoinedIgnoringCase",
            "Union() -> Intersect()",
            "a.Intersect(b, StringComparer.OrdinalIgnoreCase)");
        await Expect("Common", "Intersect() -> Union()", "a.Union(b)");
        await Expect("Chained", "Concat() -> Except()", "a.Except(b)");
        await Expect("Without", "Except() -> Concat()", "a.Concat(b)");
        await Expect("Tally", "Count() -> Sum()", "xs.Sum()");
        await Expect("TallyList", "Count() -> Sum()", "xs.Sum()");
        await Expect("Described", "Count() -> Sum()", "xs.Sum()");
        await Expect("Nested", "Concat() -> Except()", "xs.Except(tail)");
    }

    [Test]
    public async Task Leaves_alone_every_pair_whose_sibling_does_not_bind_to_the_same_type()
    {
        var r = Snippets.Rewrite(NotSwapped);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(IsNewRow)).IsEmpty()
            .Because($"every call here is refused\n{r.Dump()}");
    }

    [Test]
    public async Task The_shipped_Linq_rows_emit_as_before()
    {
        // The shipped table's own shapes, side by side with the new ones in one file. The
        // shipped rows were pinned with the new table gated off (2bed420); they must not move.
        const string Source = """
            namespace Probe;

            public static class Mixed
            {
                public static bool HasItems(int[] xs) => xs.Any();
                public static bool HasPositive(int[] xs) => xs.Any(x => x > 0);
                public static int HowMany(int[] xs) => xs.Count();
                public static int FirstBig(int[] xs) => xs.First(x => x > 10);
                public static int[] Top(IEnumerable<int> xs) => xs.OrderBy(x => x).Take(3).Concat(xs.TakeLast(1)).ToArray();
                public static int Biggest(IEnumerable<int> xs) => xs.Max() + xs.Sum();
            }
            """;

        var r = Snippets.Rewrite(Source);
        await Snippets.AssertMutatedCompiles(r);

        static string[] Rows(IEnumerable<CatalogMutant> ms) => ms.Select(
                m => $"{m.MethodName} {m.Symbol} {m.Replacement}")
            .Order().ToArray();

        await Assert.That(Rows(r.Catalog.Where(m => m.Category == "Linq" && !IsNewRow(m)))).IsEquivalentTo(new[]
        {
            "Biggest Max() -> Min() xs.Min()",
            "Biggest Sum() -> Max() xs.Max()",
            "FirstBig First() -> Last() xs.Last(x => x > 10)",
            "HasPositive Any() -> All() xs.All(x => x > 0)",
            "Top OrderBy() -> OrderByDescending() xs.OrderByDescending(x => x)",
            "Top Take() -> Skip() xs.OrderBy(x => x).Skip(3)",
        }.Order().ToArray()).Because(r.Dump());
        await Assert.That(Rows(r.Catalog.Where(IsNewRow))).IsEquivalentTo(new[]
        {
            "HowMany Count() -> Sum() xs.Sum()",
            "Top Concat() -> Except() xs.OrderBy(x => x).Take(3).Except(xs.TakeLast(1))",
            "Top TakeLast() -> SkipLast() xs.SkipLast(1)",
        }.Order().ToArray()).Because(r.Dump());
    }

    [Test]
    public async Task A_shipped_row_inside_a_conditional_access_chain_is_left_alone()
    {
        // Inside a `?.` chain the call's receiver is a member binding
        // (`.Descendants().Where(..).TakeWhile(..)`), which a ternary cannot carry out of the
        // chain: the switch emitted `d?(IsActive(n)?(.Descendants()…` (CS1525) and the backstop
        // reverted the whole file. The mutants inside the chain's lambdas are not in the chain
        // and stay.
        const string Source = """
            using System.Xml.Linq;

            namespace Probe;

            public static class Chains
            {
                public static int Index(XElement item, string name) =>
                    item.Document?.Descendants()
                        .Where(e => e.Name.LocalName == item.Name.LocalName &&
                            e.Attributes().Any(a => a.Value == name))
                        .TakeWhile(e => e != item)
                        .Count() ?? -1;

                public sealed class Box { public List<int> Items = new(); }
                public static bool? Some(Box? b) => b?.Items.Any(x => x > 0);
                public static int? Top(Box? b) => b?.Items.OrderBy(x => x).First();
                public static int? Head(int[]? xs) => xs?.Take(2).Sum();
            }
            """;

        var r = Snippets.Rewrite(Source);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Linq(r, "Some")).IsEmpty().Because(r.Dump());
        await Assert.That(Linq(r, "Top")).IsEmpty().Because(r.Dump());
        await Assert.That(Linq(r, "Head")).IsEmpty().Because(r.Dump());
        await Assert.That(Linq(r, "Index").Select(m => m.Symbol).ToArray())
            .IsEquivalentTo(new[] { "Any() -> All()" }).Because(r.Dump());
    }

    [Test]
    public async Task A_shipped_row_whose_result_is_discarded_is_left_alone()
    {
        // The same exemption's other half: a discarded call is a statement, which a ternary
        // cannot be (CS0201).
        var r = Snippets.Rewrite("""
            namespace Probe;

            public static class Dropped
            {
                public static void Statement(int[] xs) { xs.First(); xs.OrderBy(x => x); }
                public static void Lambda(int[] xs) { Action a = () => xs.First(); a(); }
            }
            """);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "Linq")).IsEmpty().Because(r.Dump());
    }

    [Test]
    public async Task Activating_a_swap_changes_the_answer()
    {
        var r = Snippets.Rewrite(Swaps);
        var asm = r.LoadMutated();
        var id = Linq(r, "Tally").Single().Id;

        int Run() => (int)Snippets.Call(asm, "Probe.Api", "Tally", new[] { 4, 5 })!;

        await Assert.That(Run()).IsEqualTo(2);
        await Assert.That(Activation.With(id, Run)).IsEqualTo(9);
    }
}
