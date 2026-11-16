using System.Reflection;

namespace Rewriter.Tests;

/// <summary>
/// ++/-- outside statement position (#527, <c>--expression-increments</c>). The shipped Update
/// row mutates <c>x++;</c> as a statement; this gate adds every other slot. What is pinned:
///
/// 1. <b>It is closed by default</b>, and the shipped statement rows do not move when it opens.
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
    public async Task Emits_nothing_unless_the_gate_is_open()
    {
        var closed = Snippets.Rewrite(Sites);
        await Assert.That(closed.Catalog.Where(m => m.Category == "Update").Select(m => m.MethodName).Distinct())
            .IsEquivalentTo(new[] { "Statement" })
            .Because($"a gated row must never turn itself on (#191)\n{closed.Dump()}");

        var open = Snippets.Rewrite(Sites, expressionIncrements: true);
        await Assert.That(open.Catalog.Where(m => m.Category == "Update" && m.MethodName != "Statement")).IsNotEmpty();
    }

    [Test]
    public async Task Statement_rows_do_not_move_when_the_gate_opens()
    {
        static string[] Shipped(Rewritten r) => r.Catalog
            .Where(m => m.Category != "Update" || !m.Symbol.Contains('('))
            .Select(m => $"{m.MethodName} {m.Category} {m.Symbol} {m.StartLine}:{m.StartColumn} {m.Replacement}")
            .Order().ToArray();

        await Assert.That(Shipped(Snippets.Rewrite(Sites, expressionIncrements: true)))
            .IsEquivalentTo(Shipped(Snippets.Rewrite(Sites)));
    }

    [Test]
    public async Task Each_slot_gets_its_rows()
    {
        var r = Snippets.Rewrite(Sites, expressionIncrements: true);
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
        // A static field initializer's lambda is reported against the static constructor.
        await Expect(".cctor", "-- -> ++ (stmt) => _ticks++");
    }

    [Test]
    public async Task Leaves_alone_every_shape_it_must_not_mutate()
    {
        var r = Snippets.Rewrite(Refused, expressionIncrements: true);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "Update")).IsEmpty()
            .Because($"every ++ here is refused\n{r.Dump()}");
    }

    [Test]
    public async Task Activating_the_mutants_changes_what_runs()
    {
        var r = Snippets.Rewrite(Sites, expressionIncrements: true);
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
