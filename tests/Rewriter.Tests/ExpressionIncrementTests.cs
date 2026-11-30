using System.Reflection;
using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// ++/-- outside statement position (#527). The Update row mutated <c>x++;</c> only as a
/// statement; now every slot is mutated, by default except the for incrementor, which is behind
/// <c>--for-increments</c> (its kills say the loop ran: docs/wayfinder/EXPRESSION-INCREMENTS.md).
/// What is pinned:
///
/// 1. <b>Only the for incrementor waits for the gate</b>, and nothing else moves when it opens.
/// 2. <b>Exact rows per slot.</b> A value slot (<c>buf[pos++]</c>, <c>--refs == 0</c>,
///    <c>var id = _next++</c>) gets the direction flip and the fix swap (<c>x++ -> ++x</c>). A
///    statement-expression slot (a for incrementor or initializer, the body of a void lambda or
///    member) gets the flip only: its value is discarded, so the swap would be equivalent.
/// 3. <b>The refusals compile.</b> A user-defined ++ (its type need not define --),
///    <c>dynamic</c>, an operand that declares a variable, and a discard slot with a symbol named
///    <c>_</c> in scope.
/// 4. <b>The mutants do what they say</b> once active: a cursor moves the wrong way, a for loop
///    walks off the front of its array, a swapped id starts one later.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class ExpressionIncrementTests
{
    private const string Sites = """
        namespace Probe;

        public sealed class Reader
        {
            private readonly byte[] _buf;
            private int _pos;

            public Reader(byte[] buf) => _buf = buf;

            public byte ReadByte() => _buf[_pos++];

            public int ReadTwo() { var a = _buf[_pos++]; var b = _buf[_pos++]; return a * 256 + b; }

            public int Position => _pos;
        }

        public static class Api
        {
            private static int _next;
            private static int _refs = 1;
            private static int _ticks;

            public static int NextId() => _next++;

            public static int PreId() { return ++_next; }

            public static bool Release() { if (--_refs == 0) { return true; } return false; }

            public static int Sum(int[] a)
            {
                var s = 0;
                for (var i = 0; i < a.Length; i++) { s += a[i]; }
                return s;
            }

            public static int Countdown(int n) { var c = 0; for (var i = n; i > 0; --i) { c += i; } return c; }

            public static int Backwards(int[] a) { var i = a.Length; var s = 0; for (i--; i >= 0; i--) { s += a[i]; } return s; }

            public static void Write(byte[] dst, ref int pos, byte v) { dst[pos++] = v; }

            public static void Tick() => _ticks++;

            public static readonly Action Ticker = () => _ticks--;

            public static Func<int> Counter() { var n = 0; return () => n++; }

            public static int Statement(int x) { x++; --x; return x; }

            public static long Wide(long x) => x-- * 2;

            public static char Letter(char c) => ++c;

            public static int? Lifted(int? x) => x++;

            public static Func<Task> Later() => async () => _ticks++;

            public static int Prop { get => _ticks; set => _ticks--; }

            public static int Local() { var n = 0; void Step() => n++; Step(); return n; }

            public static Task<int> Run(int n) => Task.Run(() => n++);
        }

        public sealed class Made
        {
            private static int _made;

            public Made() => _made++;
        }
        """;

    private const string Refused = """
        namespace Probe;

        public struct Up
        {
            public int V;
            public static Up operator ++(Up u) => new Up { V = u.V + 1 };
        }

        public static class Excluded
        {
            public static int Read(out int v) { v = 1; return v; }

            public static Up UserDefined(Up u) => u++;

            public static object Dynamic(dynamic d) => d++;

            public static int Declares(int[] a) => a[Read(out var k) - k]++;

            public static int Pattern(int[] a, object o) => a[o is int k ? k : 0]++;

            public static void DiscardParameter(List<int> xs) { var n = 0; xs.ForEach(_ => n++); }

            public static int DiscardLocal(int[] a) { var _ = 0; var s = 0; for (var i = 0; i < a.Length; i++) { s += a[i]; } return s + _; }
        }
        """;

    private static IEnumerable<Mutant> NewRows(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "Update" && m.Symbol.Contains('('));

    [Test]
    public async Task Only_the_for_incrementor_waits_for_the_gate()
    {
        var closed = Snippets.Rewrite(Sites);
        await Assert.That(closed.Catalog.Where(m => m.Symbol.EndsWith("(for)"))).IsEmpty()
            .Because($"a gated row must never turn itself on (#191)\n{closed.Dump()}");
        await Assert.That(closed.Catalog.Where(m => m.Symbol.EndsWith("(index)"))).IsNotEmpty().Because(closed.Dump());

        // Opening the gate adds the for rows and moves nothing else.
        static string[] Rest(Rewritten r) => r.Catalog
            .Where(m => !m.Symbol.EndsWith("(for)"))
            .Select(m => $"{m.MethodName} {m.Category} {m.Symbol} {m.StartLine}:{m.StartColumn} {m.Replacement}")
            .Order().ToArray();

        var open = Snippets.Rewrite(Sites, gated: [GatedOperator.ForIncrements]);
        await Assert.That(open.Catalog.Where(m => m.Symbol.EndsWith("(for)"))).IsNotEmpty();
        await Assert.That(Rest(open)).IsEquivalentTo(Rest(closed));
    }

    [Test]
    public async Task Each_slot_gets_its_rows()
    {
        var r = Snippets.Rewrite(Sites, gated: [GatedOperator.ForIncrements]);
        await Snippets.AssertMutatedCompiles(r);

        async Task Expect(string method, params string[] rows) =>
            await Assert.That(NewRows(r, method).Select(m => $"{m.Symbol} => {m.Replacement}").Order().ToArray())
                .IsEquivalentTo(rows.Order().ToArray()).Because(r.Dump());

        await Expect("ReadByte", "++ -> -- (index) => _pos--", "x++ -> ++x (index) => ++_pos");
        await Expect("ReadTwo",
            "++ -> -- (index) => _pos--", "x++ -> ++x (index) => ++_pos",
            "++ -> -- (index) => _pos--", "x++ -> ++x (index) => ++_pos");
        await Expect("NextId", "++ -> -- (value) => _next--", "x++ -> ++x (value) => ++_next");
        await Expect("PreId", "++ -> -- (value) => --_next", "++x -> x++ (value) => _next++");
        await Expect("Release", "-- -> ++ (cond) => ++_refs", "--x -> x-- (cond) => _refs--");
        await Expect("Sum", "++ -> -- (for) => i--");
        await Expect("Countdown", "-- -> ++ (for) => ++i");
        // A for initializer is a statement-expression slot too, run once: the statement row's spelling.
        await Expect("Backwards", "-- -> ++ (stmt) => i++", "-- -> ++ (for) => i++");
        await Expect("Write", "++ -> -- (index) => pos--", "x++ -> ++x (index) => ++pos");
        await Expect("Tick", "++ -> -- (stmt) => _ticks--");
        await Expect("Counter", "++ -> -- (value) => n--", "x++ -> ++x (value) => ++n");
        await Expect("Wide", "-- -> ++ (value) => x++", "x-- -> --x (value) => --x");
        await Expect("Letter", "++ -> -- (value) => --c", "++x -> x++ (value) => c++");
        await Expect("Lifted", "++ -> -- (value) => x--", "x++ -> ++x (value) => ++x");
        await Expect("Statement");
        await Expect("Later", "++ -> -- (stmt) => _ticks--");
        await Expect("set_Prop", "-- -> ++ (stmt) => _ticks++");
        await Expect("Local", "++ -> -- (stmt) => n--");
        await Expect("Run", "++ -> -- (value) => n--", "x++ -> ++x (value) => ++n");
        await Expect(".ctor", "++ -> -- (stmt) => _made--");
        // A lambda a static field initializer stores runs at call time: named by its field, not
        // the static constructor (#608).
        await Expect("Ticker", "-- -> ++ (stmt) => _ticks++");
        await Expect(".cctor");
    }

    [Test]
    public async Task A_swap_through_a_pointer_increments_the_pointee()
    {
        // `++*p` swapped is `(*p)++`, not `*p++`: csc reads the text, and `*p++` is `*(p++)`,
        // which moves the pointer and leaves the pointee alone.
        var r = Snippets.Rewrite("""
            namespace Probe;

            public static class Ptr
            {
                public static unsafe int[] Bump(int[] a)
                {
                    fixed (int* f = a)
                    {
                        var p = f;
                        a[1] = ++*p;
                    }

                    return a;
                }
            }
            """);
        await Snippets.AssertMutatedCompiles(r);

        var swap = NewRows(r, "Bump").Single(m => m.Symbol.StartsWith("++x -> x++"));
        await Assert.That(swap.Replacement).IsEqualTo("(*p)++");

        var asm = r.LoadMutated();

        int[] Bump() => (int[])Snippets.Call(asm, "Probe.Ptr", "Bump", new[] { 5, 0 })!;

        await Assert.That(Bump()).IsEquivalentTo(new[] { 6, 6 });
        await Assert.That(Activation.With(swap.Id, Bump)).IsEquivalentTo(new[] { 6, 5 });
    }

    [Test]
    public async Task Leaves_alone_every_shape_it_must_not_mutate()
    {
        var r = Snippets.Rewrite(Refused, gated: [GatedOperator.ForIncrements]);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "Update")).IsEmpty()
            .Because($"every ++ here is refused\n{r.Dump()}");
    }

    [Test]
    public async Task Activating_the_mutants_changes_what_runs()
    {
        var r = Snippets.Rewrite(Sites, gated: [GatedOperator.ForIncrements]);
        var asm = r.LoadMutated();
        var readerType = asm.GetType("Probe.Reader", throwOnError: true)!;

        int ReadTwo(byte[] bytes) =>
            (int)readerType.GetMethod("ReadTwo")!.Invoke(Activator.CreateInstance(readerType, [bytes]), null)!;

        byte[] data = [1, 2, 3];
        await Assert.That(ReadTwo(data)).IsEqualTo(258);

        var rows = NewRows(r, "ReadTwo").ToList();
        // The first read's flip reads byte 0, then steps back to -1: the second read is out of range.
        var flip = rows.First(m => m.Symbol.StartsWith("++ -> --"));
        await Assert.That(() => Activation.With(flip.Id, () => ReadTwo(data)))
            .Throws<TargetInvocationException>().WithInnerException().And.IsTypeOf<IndexOutOfRangeException>();
        // The first read's swap reads byte 1 and leaves the cursor where it was: both reads see 2.
        var swap = rows.First(m => m.Symbol.StartsWith("x++ -> ++x"));
        await Assert.That(Activation.With(swap.Id, () => ReadTwo(data))).IsEqualTo(2 * 256 + 2);

        // A flipped for incrementor walks off the front of the array.
        var sum = NewRows(r, "Sum").Single().Id;
        await Assert.That((int)Snippets.Call(asm, "Probe.Api", "Sum", new[] { 1, 2 })!).IsEqualTo(3);
        await Assert.That(() => Activation.With(sum, () => Snippets.Call(asm, "Probe.Api", "Sum", new[] { 1, 2 })))
            .Throws<TargetInvocationException>().WithInnerException().And.IsTypeOf<IndexOutOfRangeException>();
    }
}
