namespace Rewriter.Tests;

/// <summary>
/// Bitwise (#417) — the shift and exclusive-or family on integral operands: <c>&lt;&lt;</c> ↔
/// <c>&gt;&gt;</c> (<c>&gt;&gt;&gt;</c> → <c>&lt;&lt;</c>), <c>^</c> → <c>&amp;</c> and
/// <c>|</c>, <c>&amp;</c> → <c>^</c>, and the compound forms <c>^=</c>,
/// <c>&lt;&lt;=</c>, <c>&gt;&gt;=</c>, <c>&gt;&gt;&gt;=</c>. What is pinned here:
///
/// 1. <b>It is default-on</b> (measured in E50, docs/wayfinder/UNARY-BITWISE.md), and
///    the <c>&amp;</c> ↔ <c>|</c> swap and Assignment's <c>&amp;=</c> ↔ <c>|=</c> keep their rows:
///    on an integral <c>&amp;</c> the new <c>^</c> joins the same schema as its <c>|</c>. On integral and
///    enum operands that swap is reported as Bitwise too; on bools it is Logical's.
/// 2. <b>Exact rows per method</b> for every shape it mutates.
/// 3. <b>The refusals compile.</b> <c>bool</c> operands stay Logical's (no double emission,
///    and <c>a ^ b</c> on bools gets nothing), enums and nullable operands are not integral,
///    an index-from-end <c>a[^1]</c> is not an exclusive-or, and constant contexts and
///    constants that convert only because they are constant are left alone.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class BitwiseTests
{
    private const string Bits = """
        namespace Probe;

        public static class Api
        {
            public static int Left(int x, int n) => x << n;

            public static long Right(long x, int n) => x >> n;

            public static uint Unsigned(uint x, int n) => x >>> n;

            public static int Xor(int a, int b) => a ^ b;

            public static int And(int a, int b) => a & b;

            public static ulong Or(ulong a, ulong b) => a | b;

            // byte operands promote to int
            public static int Bytes(byte a, byte b) => a ^ b;

            // a real exclusive-or inside an index
            public static int Paired(int[] a, int i) => a[i ^ 1];

            public static int Packed(byte hi, byte lo) => hi << 8 | lo;

            public static int Compound(int h, int v, int n)
            {
                h ^= v;
                h <<= n;
                h >>= n;
                h >>>= n;
                return h;
            }

            public static byte CompoundByte(byte b)
            {
                b ^= 0x20;
                b <<= 1;
                return b;
            }

            // the shipped & / | rows on integral operands, untouched
            public static int Masked(int a, int b)
            {
                a &= b;
                a |= b;
                return a;
            }
        }
        """;

    private const string NotBitwise = """
        namespace Probe;

        public readonly struct Mask
        {
            public static Mask operator &(int x, Mask y) => y;

            public static Mask operator |(int x, Mask y) => y;
        }

        [Flags]
        public enum Access { None = 0, Read = 1 << 0, Write = 1 << 1, Both = Read | Write }

        public sealed class Excluded
        {
            private const int Mask = 1 << 4;

            [System.ComponentModel.DefaultValue(1 << 2)]
            public int Tagged { get; set; }

            public static int Defaulted(int x = 1 << 3) => x;

            public static int Cased(int x)
            {
                switch (x)
                {
                    case 1 << 2: return 0;
                    default: return 1;
                }
            }

            public static bool Constant(int x) => x is (1 << 2);

            public static bool Relational(int x) => x is > (1 << 2);

            // only a constant converts to byte / short implicitly
            public static byte Narrowed() { byte b = 1 << 3; return b; }

            public static short Shorted() { short s = 0x0F ^ 0x01; return s; }

            // ...and to a nullable byte, to an enum (a zero), and inside a uint sum
            public static byte? NullableNarrowed() { byte? b = 128 >> 1; return b; }

            public static Access ZeroEnum() { Access e = 1 >> 1; return e; }

            public static uint Summed() { uint value = 256u + (1 << 3); return value; }

            // bool: Logical's territory
            public static bool BoolXor(bool a, bool b) => a ^ b;

            public static bool BoolAnd(bool a, bool b) => a & b;

            public static bool? BoolOr(bool? a, bool? b) => a | b;

            public static bool BoolCompound(bool a, bool b)
            {
                a ^= b;
                return a;
            }

            // a variable the statement declares is read after it, and each switch arm would
            // scope it to its own block (CS0103)
            public static int DeclaredXor(int h)
            {
                h ^= Read(out var v);
                return h + v;
            }

            private static int Read(out int v) { v = 3; return 5; }

            // enums and nullables are not integral
            public static Access EnumXor(Access a, Access b) => a ^ b;

            public static Access EnumAnd(Access a, Access b) => a & b;

            public static int? Lifted(int? a, int? b) => a ^ b;

            public static int? LiftedOr(int? a, int? b) => a | b;

            // a user type's own operator, with an int on the left
            public static Mask UserOperator(int a, Mask b) => a & b;

            public static int? LiftedShift(int? a) => a << 1;

            // index-from-end is a prefix ^, not an exclusive-or
            public static int Last(int[] a) => a[^1];

            public static Span<int> Tail(int[] a) => a.AsSpan()[^2..];

            public static System.Linq.Expressions.Expression<Func<int, int>> Tree() => x => x << 1;
        }
        """;

    // The #417 rows: the & <-> | swap, reported as Bitwise on integral operands too, is pinned on its own below.
    private static IEnumerable<Mutant> Bitwise(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "Bitwise" && m.Symbol is not ("&  ->  |" or "|  ->  &"));

    [Test]
    public async Task Swaps_each_shift_and_exclusive_or()
    {
        var r = Snippets.Rewrite(Bits);
        await Snippets.AssertMutatedCompiles(r);

        async Task Expect(string method, params string[] rows) =>
            await Assert.That(Bitwise(r, method).Select(m => $"{m.Symbol} => {m.Replacement}").Order().ToArray())
                .IsEquivalentTo(rows.Order().ToArray()).Because(r.Dump());

        await Expect("Left", "<<  ->  >> => x >> n");
        await Expect("Right", ">>  ->  << => x << n");
        await Expect("Unsigned", ">>>  ->  << => x << n");
        await Expect("Xor", "^  ->  & => a & b", "^  ->  | => a | b");
        await Expect("And", "&  ->  ^ => a ^ b");
        // | gains no ^: on disjoint bit fields the two agree (E50)
        await Expect("Or");
        await Expect("Bytes", "^  ->  & => a & b", "^  ->  | => a | b");
        await Expect("Paired", "^  ->  & => i & 1", "^  ->  | => i | 1");
        await Expect("Packed", "<<  ->  >> => hi >> 8");
        await Expect("Compound",
            "^= -> &= => h &= v;", "^= -> |= => h |= v;",
            "<<= -> >>= => h >>= n;", ">>= -> <<= => h <<= n;", ">>>= -> <<= => h <<= n;");
        await Expect("CompoundByte", "^= -> &= => b &= 0x20;", "^= -> |= => b |= 0x20;", "<<= -> >>= => b >>= 1;");
        await Expect("Masked");
    }

    [Test]
    public async Task Logical_and_Assignment_rows_keep_their_shape()
    {
        static IEnumerable<string> Operators(Rewritten r, string method) => r.In(method)
            .Where(m => m.Category is "Logical" or "Assignment" or "Bitwise")
            .Select(m => $"{m.Category} {m.Symbol}").Order();

        var bools = Snippets.Rewrite(NotBitwise);
        await Assert
            .That(Operators(bools, "BoolAnd"))
            .IsEquivalentTo(new[] { "Logical &  ->  |" })
            .Because(bools.Dump());
        await Assert.That(Operators(bools, "BoolXor")).IsEmpty().Because(bools.Dump());
        await Assert.That(Operators(bools, "BoolCompound")).IsEmpty().Because(bools.Dump());

        // On integral and enum operands & <-> | is a bit operation, so it is reported as Bitwise, not Logical: a
        // hashing library is not full of boolean logic.
        var ints = Snippets.Rewrite(Bits);
        await Assert.That(Operators(ints, "And"))
            .IsEquivalentTo(new[] { "Bitwise &  ->  ^", "Bitwise &  ->  |" }).Because(ints.Dump());
        await Assert.That(Operators(ints, "Or")).IsEquivalentTo(new[] { "Bitwise |  ->  &" }).Because(ints.Dump());
        await Assert.That(Operators(bools, "EnumAnd")).IsEquivalentTo(new[] { "Bitwise &  ->  |" })
            .Because(bools.Dump());
        await Assert.That(Operators(bools, "LiftedOr")).IsEquivalentTo(new[] { "Bitwise |  ->  &" })
            .Because(bools.Dump());
        await Assert.That(Operators(bools, "BoolOr")).IsEquivalentTo(new[] { "Logical |  ->  &" })
            .Because(bools.Dump());
        await Assert.That(Operators(bools, "UserOperator")).IsEquivalentTo(new[] { "Logical &  ->  |" })
            .Because(bools.Dump());
        await Assert.That(Operators(ints, "Masked"))
            .IsEquivalentTo(new[] { "Assignment &= -> |=", "Assignment |= -> &=" }).Because(ints.Dump());
    }

    [Test]
    public async Task Leaves_alone_every_shape_it_must_not_swap()
    {
        var r = Snippets.Rewrite(NotBitwise);
        await Snippets.AssertMutatedCompiles(r);

        // The & <-> | swap is every operand type's; on enums and nullables it is reported as Bitwise too.
        await Assert.That(r.Catalog.Where(m => m.Category == "Bitwise" && m.Symbol is not ("&  ->  |" or "|  ->  &")))
            .IsEmpty().Because($"every operator here is refused\n{r.Dump()}");
    }

    [Test]
    public async Task Activating_the_mutant_swaps_the_operator()
    {
        var r = Snippets.Rewrite(Bits);
        var asm = r.LoadMutated();
        var shift = Bitwise(r, "Left").Single().Id;
        var and = Bitwise(r, "Xor").Single(m => m.Symbol == "^  ->  &").Id;
        var compound = Bitwise(r, "Compound").Single(m => m.Symbol == "^= -> |=").Id;

        await Assert.That((int)Snippets.Call(asm, "Probe.Api", "Left", 8, 2)!).IsEqualTo(32);
        await Assert.That(Activation.With(shift, () => (int)Snippets.Call(asm, "Probe.Api", "Left", 8, 2)!)).IsEqualTo(
            2);
        await Assert.That(Activation.With(and, () => (int)Snippets.Call(asm, "Probe.Api", "Xor", 6, 3)!)).IsEqualTo(2);
        await Assert.That(Activation.With(compound, () => (int)Snippets.Call(asm, "Probe.Api", "Compound", 6, 3, 0)!))
            .IsEqualTo(7);
    }
}
