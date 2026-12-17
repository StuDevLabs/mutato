using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// Null handling, category <c>NullHandling</c>, behind <c>--null-handling</c>:
/// <c>a ?? b</c> → <c>a</c> and → <c>b</c>, <c>x?.M()</c> → <c>x.M()</c> (each <c>?</c> of a
/// chain on its own), <c>x ??= y</c> → <c>x = y</c>. What is pinned here:
///
/// 1. <b>It is closed by default.</b> A gated row must never turn itself on, and no
///    shipped row moves when the gate opens.
/// 2. <b>Exact rows per method</b> for every positive shape.
/// 3. <b>The NRT-flow carve-out.</b> No row where nullable flow analysis proves the operand
///    non-null (after a null check, a non-nullable local or parameter, a <c>new</c>); rows
///    where it may be null, where nullable is disabled, and where the value is oblivious.
/// 4. <b>Type validity, compiled.</b> An arm whose type differs from the site's (<c>n ?? 0</c>
///    → <c>n</c> on an <c>int?</c>), a nullable value receiver (<c>n?.CompareTo(1)</c>), a void
///    expression body, a declared variable, a throw arm.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class NullHandlingTests
{
    private const string Emitted = """
        namespace Probe;

        public sealed class Node
        {
            public Node? Next;
            public string? Name;
        }

        public static class Api
        {
            private static string? _cache;

            public static string Coalesce(string? s) => s ?? "none";

            // n alone is an int?, the site an int: only the right arm keeps the type
            public static int CoalesceValue(int? n) => n ?? 0;

            public static int? Member(string? s) => s?.Length;

            public static string? Invoked(string? s) => s?.Trim();

            public static int? Element(int[]? xs) => xs?[0];

            public static string? Chained(Node? n) => n?.Next?.Name;

            // ?. feeding ??: the conditional access stays an int? inside the coalesce
            public static int LengthOr(string? s) => s?.Length ?? -1;

            public static string Cached() => _cache ??= Load();

            public static int Filled(List<int>? xs)
            {
                xs ??= new List<int>();
                xs.Add(1);
                return xs.Count;
            }

            public static void Notify(Action? a)
            {
                a?.Invoke();
            }

            public static string Interpolated(string? s) => $"[{s?.Length}]";

            // a guard: the throw arm is never offered, the guard's removal is
            public static string Guarded(string? s) => s ?? throw new ArgumentNullException(nameof(s));

            // -> b would skip the out write v is read after (CS0165)
            public static string OutArm()
            {
                int v;
                var r = Read(out v) ?? "x";
                return r + v;
            }

            private static string? Read(out int v) { v = 1; return null; }

            private static string Load() => "loaded";
        }
        """;

    private const string Disabled = """
        #nullable disable
        namespace Probe;

        public static class Legacy
        {
            public static string Field;

            public static string Get() => null;

            public static string Coalesce(string s) => s ?? "none";

            public static int? Member(string s) => s?.Length;

            public static string Assigned(string s)
            {
                s ??= "x";
                return s;
            }
        }

        #nullable enable
        public static class Modern
        {
            // oblivious: Roslyn reports NotNull, but only because it cannot say otherwise
            public static string Oblivious() => Legacy.Get() ?? "none";

            public static int? ObliviousMember() => Legacy.Field?.Length;
        }
        """;

    private const string Refused = """
        using System.Linq.Expressions;

        namespace Probe;

        public sealed class Node
        {
            public Node? Next;
            public string? Name;
            public string Label = "";
        }

        public sealed class Refused : IDisposable
        {
            private IDisposable? _inner;
            private List<int> _items = new();

            // proven non-null: after a null check
            public static string AfterCheck(string? s)
            {
                if (s == null)
                {
                    return "";
                }

                return s ?? "x";
            }

            public static int? AccessAfterCheck(string? s)
            {
                if (s is null)
                {
                    return null;
                }

                return s?.Length;
            }

            // proven non-null: a non-nullable parameter and local
            public static string NonNullable(string s) => s ?? "x";

            public static string Local()
            {
                string t = "a";
                return t ?? "x";
            }

            public static string LocalAssigned()
            {
                string t = "a";
                t ??= "b";
                return t;
            }

            public List<int> Items() => _items ??= new List<int>();

            // proven non-null: a new
            public static string? Fresh() => new Node()?.Name;

            // a chain whose second receiver is non-nullable: only the first ? is a question
            public static int? Label(Node? n) => n?.Label?.Length;

            // nullable value receivers reach the underlying type's members
            public static int? Compared(int? n) => n?.CompareTo(1);

            public static string? Text(int? n) => n?.ToString();

            // x ??= y is an int, x = y an int?
            public static int IntCache(int? n)
            {
                int r = n ??= 1;
                return r;
            }

            // a void expression body cannot be a ternary
            public void Dispose() => _inner?.Dispose();

            public static void Each(List<IDisposable?> xs) => xs.ForEach(x => x?.Dispose());

            // the null literal: -> a is equivalent, -> b has no type of its own
            public static string? NullArm(string? s) => s ?? null;

            // declared variables would be declared twice
            public static bool Declared(Dictionary<string, string>? d) => d?.TryGetValue("k", out var v) == true;

            public static void DeclaredStatement(Dictionary<string, string>? d)
            {
                d?.TryGetValue("k", out var v);
            }

            public static string Pattern(object? o) => (o is string s ? s : null) ?? "x";

            // an out write the comparison makes definite: the ternary loses that state
            public static string OutCompared(Dictionary<string, string>? d)
            {
                string? v;
                if (d?.TryGetValue("k", out v) == true)
                {
                    return v;
                }

                return "";
            }

            public static string OutCoalesced(Dictionary<string, string>? d)
            {
                string? v;
                if (d?.TryGetValue("k", out v) ?? false)
                {
                    return v;
                }

                return "";
            }

            // an expression tree keeps its shape
            public static Expression<Func<string?, string>> Tree() => s => s ?? "x";
        }
        """;

    // Shapes that stress the schema rather than the rule: each must compile with the gate open.
    private const string Stressed = """
        namespace Probe;

        public sealed class Node
        {
            public Node? Next;
            public string? Name;
            public int Count;
            public event EventHandler? Changed;
            public Node? Find(string? key) => key is null ? null : this;
            public void Raise() { Changed?.Invoke(this, EventArgs.Empty); }
        }

        public static class Stress
        {
            public static int? Nested(Node? n, string? k) => n?.Find(k?.Trim())?.Count;

            public static string? Grouped(string? a, string? b) => (a ?? b)?.Trim();

            public static int Suppressed(Node? n) => n?.Next!.Count ?? 0;

            public static async Task<int?> Awaited(Func<Task<int>>? f) => f is null ? null : await f();

            public static async Task<string?> AwaitedAccess(Task<string>? t) => t is null ? null : (await t)?.Trim();

            public static async Task Drained(Task? t) => await (t ?? Task.CompletedTask);

            public static void Assigned(Node? n)
            {
                n?.Name = "x";
                n?.Count += 1;
            }

            public static string Ternary(bool c, string? a) => c ? a ?? "x" : a?.Trim() ?? "y";

            public static IEnumerable<int> Widened(List<int>? xs) => xs ?? Enumerable.Empty<int>();

            public static object Boxed(int? n) => n ?? (object)"none";

            public static int Indexed(Dictionary<string, int>? d) => d?["k"] ?? 0;

            public static string Chain3(Node? n) => n?.Next?.Next?.Name ?? "";

            public static Func<int?> Captured(string? s) => () => s?.Length;

            public static T? Generic<T>(T? a, T? b) where T : class => a ?? b;

            public static string Switched(string? s) => s?.Length switch { null => "none", _ => "some" };
        }
        """;

    private static IEnumerable<CatalogMutant> Rows(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "NullHandling");

    [Test]
    public async Task Emits_nothing_unless_the_gate_is_open()
    {
        var closed = Snippets.Rewrite(Emitted);
        await Assert.That(closed.Catalog.Where(m => m.Category == "NullHandling")).IsEmpty()
            .Because($"a gated row must never turn itself on\n{closed.Dump()}");

        var open = Snippets.Rewrite(Emitted, gated: [GatedOperator.NullHandling]);
        await Assert.That(open.Catalog.Where(m => m.Category == "NullHandling")).IsNotEmpty();
    }

    [Test]
    public async Task Shipped_rows_do_not_move_when_the_gate_opens()
    {
        static string[] Shipped(Rewritten r) => r.Catalog
            .Where(m => m.Category != "NullHandling")
            .Select(m => $"{m.MethodName} {m.Category} {m.Symbol} {m.StartLine}:{m.StartColumn} {m.Replacement}")
            .Order().ToArray();

        foreach (var source in new[] { Emitted, Disabled, Refused })
        {
            await Assert.That(Shipped(Snippets.Rewrite(source, gated: [GatedOperator.NullHandling])))
                .IsEquivalentTo(Shipped(Snippets.Rewrite(source)));
        }
    }

    [Test]
    public async Task Mutates_each_shape()
    {
        var r = Snippets.Rewrite(Emitted, gated: [GatedOperator.NullHandling]);
        await Snippets.AssertMutatedCompiles(r);

        async Task Expect(string method, params string[] rows) =>
            await Assert.That(Rows(r, method).Select(m => $"{m.Symbol} => {m.Replacement}").Order().ToArray())
                .IsEquivalentTo(rows.Order().ToArray()).Because(r.Dump());

        await Expect("Coalesce", "a ?? b -> a => s", "a ?? b -> b => \"none\"");
        await Expect("CoalesceValue", "a ?? b -> b => 0");
        await Expect("Member", "?. -> . => s.Length");
        await Expect("Invoked", "?. -> . => s.Trim()");
        await Expect("Element", "?[] -> [] => xs[0]");
        await Expect("Chained", "?. -> . => n.Next?.Name", "?. -> . => n?.Next.Name");
        await Expect("LengthOr", "?. -> . => s.Length", "a ?? b -> b => -1");
        await Expect("Cached", "??= -> = => _cache = Load()");
        await Expect("Filled", "??= -> = => xs = new List<int>();");
        await Expect("Notify", "?. -> . => a.Invoke();");
        await Expect("Interpolated", "?. -> . => s.Length");
        await Expect("Guarded", "a ?? b -> a => s");
        await Expect("OutArm", "a ?? b -> a => Read(out v)");
    }

    [Test]
    public async Task Emits_where_nullable_analysis_cannot_say()
    {
        var r = Snippets.Rewrite(Disabled, gated: [GatedOperator.NullHandling]);
        await Snippets.AssertMutatedCompiles(r);

        async Task Expect(string method, params string[] rows) =>
            await Assert.That(Rows(r, method).Select(m => $"{m.Symbol} => {m.Replacement}").Order().ToArray())
                .IsEquivalentTo(rows.Order().ToArray()).Because(r.Dump());

        await Expect("Coalesce", "a ?? b -> a => s", "a ?? b -> b => \"none\"");
        await Expect("Member", "?. -> . => s.Length");
        await Expect("Assigned", "??= -> = => s = \"x\";");
        await Expect("Oblivious", "a ?? b -> a => Legacy.Get()", "a ?? b -> b => \"none\"");
        await Expect("ObliviousMember", "?. -> . => Legacy.Field.Length");
    }

    [Test]
    public async Task Leaves_alone_every_shape_it_must_not_touch()
    {
        var r = Snippets.Rewrite(Refused, gated: [GatedOperator.NullHandling]);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "NullHandling" && m.MethodName != "Label")).IsEmpty()
            .Because($"every site here is proven non-null or refused\n{r.Dump()}");
        await Assert.That(Rows(r, "Label").Select(m => $"{m.Symbol} => {m.Replacement}"))
            .IsEquivalentTo(new[] { "?. -> . => n.Label?.Length" }).Because(r.Dump());
    }

    [Test]
    public async Task Every_mutant_compiles_with_every_operator_on()
    {
        foreach (var source in new[] { Emitted, Disabled, Refused, Stressed })
        {
            await Snippets.AssertMutatedCompiles(Snippets.RewriteWithEveryOperator(source));
        }
    }

    [Test]
    public async Task Stressed_shapes_compile()
    {
        var r = Snippets.Rewrite(Stressed, gated: [GatedOperator.NullHandling]);
        await Snippets.AssertMutatedCompiles(r);
    }

    [Test]
    public async Task Removing_the_conditional_access_throws_on_null()
    {
        var r = Snippets.Rewrite(Emitted, gated: [GatedOperator.NullHandling]);
        var asm = r.LoadMutated();
        var removed = Rows(r, "Invoked").Single().Id;

        await Assert.That(Snippets.Call(asm, "Probe.Api", "Invoked", [null])).IsNull();
        var thrown = Activation.With(removed, () =>
        {
            try
            {
                Snippets.Call(asm, "Probe.Api", "Invoked", [null]);
                return null;
            }
            catch (System.Reflection.TargetInvocationException e)
            {
                return e.InnerException;
            }
        });
        await Assert.That(thrown).IsTypeOf<NullReferenceException>();
        await Assert.That(Activation.With(removed, () => Snippets.Call(asm, "Probe.Api", "Invoked", " a ")))
            .IsEqualTo("a");
    }

    [Test]
    public async Task Each_coalesce_arm_takes_its_own_path()
    {
        var r = Snippets.Rewrite(Emitted, gated: [GatedOperator.NullHandling]);
        var asm = r.LoadMutated();
        var left = Rows(r, "Coalesce").Single(m => m.Symbol == "a ?? b -> a").Id;
        var right = Rows(r, "Coalesce").Single(m => m.Symbol == "a ?? b -> b").Id;

        await Assert.That(Snippets.Call(asm, "Probe.Api", "Coalesce", [null])).IsEqualTo("none");
        await Assert.That(Activation.With(left, () => Snippets.Call(asm, "Probe.Api", "Coalesce", [null]))).IsNull();
        await Assert.That(Activation.With(right, () => Snippets.Call(asm, "Probe.Api", "Coalesce", "s")))
            .IsEqualTo("none");
    }
}
