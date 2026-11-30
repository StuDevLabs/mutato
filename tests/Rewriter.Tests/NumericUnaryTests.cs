using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// Numeric unary (#417) — the Unary category's new rows beside <c>!x -> x</c>: a sign flip
/// <c>-x</c> ↔ <c>+x</c> on a numeric operand, and <c>~x -> x</c> on an integral one. What is
/// pinned here:
///
/// 1. <b>It is closed by default.</b> A gated row must never turn itself on (#191), and
///    <c>!x -> x</c> does not move when the gate opens.
/// 2. <b>Exact rows per method</b> for every shape it mutates.
/// 3. <b>The refusals compile.</b> Each shape it leaves alone is compiled with the gate open:
///    a signed literal in a constant context (const, attribute, case label, parameter default,
///    patterns, enum member), a constant that only converts because it is constant
///    (<c>short s = -1;</c>), unsigned operands (<c>+u</c> → <c>-u</c> is a <c>long</c>, and
///    <c>-ulong</c> does not exist), a zero, and the index-from-end <c>^1</c>, which is a
///    prefix operator too.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class NumericUnaryTests
{
    private const string Signs = """
        namespace Probe;

        public static class Api
        {
            public static int Negated(int x) => -x;

            public static long NegatedLong(long x) => -x;

            public static double NegatedDouble(double x) => -x;

            public static decimal Plus(decimal x) => +x;

            public static int Sentinel(bool found) { if (!found) return -1; return 1; }

            // a byte operand promotes to int either way
            public static int Promoted(byte b) => -b;

            // the uint operand of -u is long: +u is uint, and the ternary is long again
            public static int Complemented(int x) => ~x;

            public static uint Masked(uint flags, uint bit) => flags & ~bit;

            public static int ComplementedByte(byte b) => ~b;

            public static int Nested(int x) => - -x;

            public static int Logical(bool b) => !b ? 1 : 0;
        }
        """;

    private const string NotFlipped = """
        using System.ComponentModel;

        namespace Probe;

        public enum Level { Low = -1, High = +1 }

        public sealed class Excluded
        {
            private const int Floor = -1;

            [DefaultValue(-1)]
            public int Tagged { get; set; }

            public static int Defaulted(int x = -1) => x;

            public static int Cased(int x)
            {
                switch (x)
                {
                    case -1: return 0;
                    default: return 1;
                }
            }

            public static bool Constant(int x) => x is -1;

            public static bool Relational(int x) => x is > -1 and < +10;

            public static string Armed(int x) => x switch { -1 => "neg", _ => "other" };

            // only constants convert to short / byte / uint implicitly
            public static short Short() { short s = -1; return s; }

            public static sbyte Signed() { sbyte s = -128; return s; }

            public static uint Unsigned() { uint u = +5; return u; }

            public static sbyte Complement() { sbyte s = ~0; return s; }

            // unsigned: +u -> -u would be a long; -ulong does not exist
            public static uint PlusUnsigned(uint u) => +u;

            public static long MinusUnsigned(uint u) => -u;

            public static ulong PlusUlong(ulong u) => +u;

            // the operand of int.MinValue's spelling is the uint 2147483648
            public static int Min() => -2147483648;

            // a signed minimum: -int.MinValue overflows a checked constant (CS0220)
            public static int PlusMin() => +int.MinValue;

            public static long PlusLongMin() => +(long.MinValue);

            // zero: -0 is 0
            public static int Zero() => -0;

            // index-from-end is a prefix ^, not a sign or a complement
            public static int Last(int[] a) => a[^1];

            public static int[] Tail(int[] a) => a[^2..^0];

            // not numeric: user-defined operators and nullable operands
            public static TimeSpan Back(TimeSpan t) => -t;

            public static int? Lifted(int? x) => -x;

            // an expression tree keeps its shape
            public static System.Linq.Expressions.Expression<Func<int, int>> Tree() => x => -x;
        }
        """;

    private static IEnumerable<Mutant> NewRows(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "Unary" && m.Symbol != "!x -> x");

    [Test]
    public async Task Emits_nothing_unless_the_gate_is_open()
    {
        var closed = Snippets.Rewrite(Signs);
        await Assert.That(closed.Catalog.Where(m => m.Category == "Unary").Select(m => m.Symbol).Distinct())
            .IsEquivalentTo(new[] { "!x -> x" })
            .Because($"a gated row must never turn itself on (#191)\n{closed.Dump()}");

        var open = Snippets.Rewrite(Signs, gated: [GatedOperator.NumericUnary]);
        await Assert.That(open.Catalog.Where(m => m.Category == "Unary" && m.Symbol != "!x -> x")).IsNotEmpty();
    }

    [Test]
    public async Task Flips_each_sign_and_drops_each_complement()
    {
        var r = Snippets.Rewrite(Signs, gated: [GatedOperator.NumericUnary]);
        await Snippets.AssertMutatedCompiles(r);

        async Task Expect(string method, params string[] rows) =>
            await Assert.That(NewRows(r, method).Select(m => $"{m.Symbol} => {m.Replacement}").Order().ToArray())
                .IsEquivalentTo(rows.Order().ToArray()).Because(r.Dump());

        await Expect("Negated", "-x -> +x => +x");
        await Expect("NegatedLong", "-x -> +x => +x");
        await Expect("NegatedDouble", "-x -> +x => +x");
        await Expect("Plus", "+x -> -x => -x");
        await Expect("Sentinel", "-x -> +x => +1");
        await Expect("Promoted", "-x -> +x => +b");
        await Expect("Complemented", "~x -> x => x");
        await Expect("Masked", "~x -> x => bit");
        await Expect("ComplementedByte", "~x -> x => b");
        await Expect("Nested", "-x -> +x => +-x", "-x -> +x => +x");
        await Expect("Logical");
    }

    [Test]
    public async Task Logical_not_does_not_move_when_the_gate_opens()
    {
        static string[] Shipped(Rewritten r) => r.Catalog
            .Where(m => m.Category != "Unary" || m.Symbol == "!x -> x")
            .Select(m => $"{m.MethodName} {m.Category} {m.Symbol} {m.StartLine}:{m.StartColumn} {m.Replacement}")
            .Order().ToArray();

        await Assert.That(Shipped(Snippets.Rewrite(Signs, gated: [GatedOperator.NumericUnary])))
            .IsEquivalentTo(Shipped(Snippets.Rewrite(Signs)));
    }

    [Test]
    public async Task Leaves_alone_every_shape_it_must_not_flip()
    {
        var r = Snippets.Rewrite(NotFlipped, gated: [GatedOperator.NumericUnary]);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "Unary")).IsEmpty()
            .Because($"every sign and complement here is refused\n{r.Dump()}");
    }

    [Test]
    public async Task Activating_the_mutant_flips_the_sign()
    {
        var r = Snippets.Rewrite(Signs, gated: [GatedOperator.NumericUnary]);
        var asm = r.LoadMutated();
        var neg = NewRows(r, "Negated").Single().Id;
        var not = NewRows(r, "Complemented").Single().Id;

        await Assert.That((int)Snippets.Call(asm, "Probe.Api", "Negated", 3)!).IsEqualTo(-3);
        await Assert.That(Activation.With(neg, () => (int)Snippets.Call(asm, "Probe.Api", "Negated", 3)!)).IsEqualTo(3);
        await Assert.That(
            Activation.With(not, () => (int)Snippets.Call(asm, "Probe.Api", "Complemented", 5)!)).IsEqualTo(5);
    }
}
