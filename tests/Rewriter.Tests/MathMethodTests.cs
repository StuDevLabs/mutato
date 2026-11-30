using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// <c>Math.*</c> pairs (#419): <c>Min↔Max</c>, <c>Floor↔Ceiling</c>, <c>Round↔Truncate</c> on
/// <c>System.Math</c> and <c>System.MathF</c>, category <c>Math</c>. Table rows on the
/// generalised sibling swap (<see cref="SiblingSwap"/>), entry for entry the F# front-end's
/// static <c>Math</c> table. Opt-in behind <c>--math-methods</c> after its corpus measurement
/// (docs/wayfinder/MATH-DATETIME-SWAPS.md), so the gate is pinned closed as well as open. Three things are pinned:
///
/// 1. <b>Only the BCL method moves.</b> A user <c>Min</c>, generic math (<c>T.Min</c>,
///    <c>double.Max</c>) and a <c>using static</c> call are not claimed.
/// 2. <b>Every offered mutant compiles.</b> <c>Round</c>'s digits and <c>MidpointRounding</c>
///    overloads have no <c>Truncate</c> twin, so the exact-overload proof refuses them.
/// 3. <b>No provable equivalent.</b> Floor, Ceiling, Round and Truncate all return an
///    integer-valued argument unchanged, so a rounding of something already integral
///    (<c>Math.Floor((double)(a / b))</c>) is refused.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class MathMethodTests
{
    private const string Maths = """
        namespace Probe;

        public static class Api
        {
            public static int Lo(int a, int b) => Math.Min(a, b);
            public static long Hi(long a, int b) => Math.Max(a, b);
            public static double LoDouble(double a, double b) => Math.Min(a, b);
            public static decimal HiDecimal(decimal a, decimal b) => Math.Max(a, b);
            public static double Down(double x) => Math.Floor(x);
            public static decimal UpDecimal(decimal x) => Math.Ceiling(x);
            public static double Rounded(double x) => Math.Round(x);
            public static decimal Truncated(decimal x) => Math.Truncate(x);
            public static double Qualified(double x) => System.Math.Ceiling(x);
            public static float LoSingle(float a, float b) => MathF.Min(a, b);
            public static float DownSingle(float x) => MathF.Floor(x);
            public static float RoundedSingle(float x) => MathF.Round(x);
            public static float TruncatedSingle(float x) => MathF.Truncate(x);

            // a ratio cast before the division is not integral: the rounding is real
            public static double Pages(int count, int size) => Math.Ceiling((double)count / size);

            // nested: one row per call, each replacement the ORIGINAL text with one name changed
            public static int Clamp(int v, int lo, int hi) => Math.Max(lo, Math.Min(v, hi));
        }
        """;

    // Shapes the operator must NOT touch: same NAME, different METHOD; an overload with no
    // twin; a rounding of an integral value.
    private const string Untouched = """
        using System.Linq.Expressions;
        using System.Numerics;
        using static System.Math;

        namespace Probe;

        public static class MyMath
        {
            public static int Min(int a, int b) => a;
            public static double Floor(double x) => x;
        }

        public static class Excluded
        {
            public static int User(int a, int b) => MyMath.Min(a, b);
            public static double UserFloor(double x) => MyMath.Floor(x);

            // Round's other overloads have no Truncate twin
            public static double RoundTo(double x) => Math.Round(x, 2);
            public static double RoundAway(double x) => Math.Round(x, MidpointRounding.AwayFromZero);
            public static decimal RoundToEven(decimal x) => Math.Round(x, 2, MidpointRounding.ToEven);
            public static float RoundToSingle(float x) => MathF.Round(x, 1);

            // generic math: a different containing type, not claimed
            public static T GenericMin<T>(T a, T b) where T : INumber<T> => T.Min(a, b);
            public static double DoubleMax(double a, double b) => double.Max(a, b);
            public static double DoubleFloor(double x) => double.Floor(x);

            // using static: no qualifier to swap the name behind
            public static int Imported(int a, int b) => Min(a, b);

            // rounding an integral value returns it unchanged in every direction
            public static double Halved(int n) => Math.Floor((double)(n / 2));
            public static decimal Whole(long n) => Math.Round((decimal)n);
            public static double Narrowed(double x) => Math.Ceiling((double)(long)x);

            // a named argument keeps its name, and Truncate's parameter is `d`, not Round's `a`
            public static double NamedRound(double x) => Math.Round(a: x);
            public static double NamedTruncate(double x) => Math.Truncate(d: x);

            // a variable an argument declares would be declared in both arms (CS0128)
            public static int Capped(string s, int cap) => Math.Min(int.TryParse(s, out var n) ? n : 0, cap);

            // expression trees
            public static Expression<Func<int, int, int>> Tree() => (a, b) => Math.Min(a, b);

            // Enumerable.Min is the Linq table's, never Math's
            public static int Smallest(int[] xs) => xs.Min();
        }
        """;

    private static string[] Rows(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "Math").Select(m => $"{m.Symbol} => {m.Replacement}").ToArray();

    [Test]
    public async Task Gate_closed_emits_no_Math_rows()
    {
        var closed = Snippets.Rewrite(Maths);
        await Assert.That(closed.Catalog.Where(m => m.Category == "Math")).IsEmpty().Because(closed.Dump());

        var open = Snippets.Rewrite(Maths, gated: [GatedOperator.MathMethods]);
        await Assert.That(open.Catalog.Where(m => m.Category == "Math")).IsNotEmpty();

        // Opening the gate adds Math rows and nothing else.
        static string[] Shipped(Rewritten r) => r.Catalog.Where(m => m.Category != "Math")
            .Select(m => $"{m.MethodName} {m.Category} {m.Symbol} => {m.Replacement}").Order().ToArray();

        await Assert.That(Shipped(open)).IsEquivalentTo(Shipped(closed));
    }

    [Test]
    public async Task Swaps_each_Math_method_for_its_sibling()
    {
        var r = Snippets.Rewrite(Maths, gated: [GatedOperator.MathMethods]);
        await Snippets.AssertMutatedCompiles(r);

        var expected = new Dictionary<string, string[]>
        {
            ["Lo"] = ["Min() -> Max() => Math.Max(a, b)"],
            ["Hi"] = ["Max() -> Min() => Math.Min(a, b)"],
            ["LoDouble"] = ["Min() -> Max() => Math.Max(a, b)"],
            ["HiDecimal"] = ["Max() -> Min() => Math.Min(a, b)"],
            ["Down"] = ["Floor() -> Ceiling() => Math.Ceiling(x)"],
            ["UpDecimal"] = ["Ceiling() -> Floor() => Math.Floor(x)"],
            ["Rounded"] = ["Round() -> Truncate() => Math.Truncate(x)"],
            ["Truncated"] = ["Truncate() -> Round() => Math.Round(x)"],
            ["Qualified"] = ["Ceiling() -> Floor() => System.Math.Floor(x)"],
            ["LoSingle"] = ["Min() -> Max() => MathF.Max(a, b)"],
            ["DownSingle"] = ["Floor() -> Ceiling() => MathF.Ceiling(x)"],
            ["RoundedSingle"] = ["Round() -> Truncate() => MathF.Truncate(x)"],
            ["TruncatedSingle"] = ["Truncate() -> Round() => MathF.Round(x)"],
            ["Pages"] = ["Ceiling() -> Floor() => Math.Floor((double)count / size)"],
            ["Clamp"] =
            [
                "Max() -> Min() => Math.Min(lo, Math.Min(v, hi))",
                "Min() -> Max() => Math.Max(v, hi)",
            ],
        };

        foreach (var (method, rows) in expected)
        {
            await Assert.That(Rows(r, method).Order().ToArray()).IsEquivalentTo(rows.Order().ToArray())
                .Because($"{method}\n{r.Dump()}");
        }

        await Assert.That(r.Catalog.Count(m => m.Category == "Math"))
            .IsEqualTo(expected.Values.Sum(v => v.Length)).Because(r.Dump());
    }

    [Test]
    public async Task Leaves_alone_look_alikes_unpaired_overloads_and_integral_roundings()
    {
        var r = Snippets.Rewrite(Untouched, gated: [GatedOperator.MathMethods]);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "Math")).IsEmpty()
            .Because($"none of these is a swappable, observable Math call\n{r.Dump()}");
        await Assert.That(r.In("Smallest").Where(m => m.Category == "Linq").Select(m => m.Symbol))
            .IsEquivalentTo(new[] { "Min() -> Max()" }).Because(r.Dump());
    }

    [Test]
    public async Task A_user_defined_conversion_is_not_looked_through()
    {
        // `(double)(Halves)n` starts from an int but converts through user code, which may
        // return a fraction: 3 half-units is 1.5. Only built-in conversions keep a whole number
        // whole, so this Floor is a real mutant, not an integral rounding.
        const string Source = """
            namespace Probe;

            public readonly record struct Halves(int Count)
            {
                public static explicit operator Halves(int n) => new(n);
                public static explicit operator double(Halves h) => h.Count / 2.0;
            }

            public static class Api
            {
                public static double FloorHalves(int n) => Math.Floor((double)(Halves)n);
            }
            """;

        var r = Snippets.Rewrite(Source, gated: [GatedOperator.MathMethods]);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Rows(r, "FloorHalves"))
            .IsEquivalentTo(new[] { "Floor() -> Ceiling() => Math.Ceiling((double)(Halves)n)" }).Because(r.Dump());

        var asm = r.LoadMutated();
        var id = r.In("FloorHalves").Single(m => m.Category == "Math").Id;

        double Run() => (double)Snippets.Call(asm, "Probe.Api", "FloorHalves", 3)!;

        await Assert.That(Run()).IsEqualTo(1.0);
        await Assert.That(Activation.With(id, Run)).IsEqualTo(2.0);
    }

    [Test]
    public async Task Each_swap_is_inert_at_baseline_and_live_when_selected()
    {
        var r = Snippets.Rewrite(Maths, gated: [GatedOperator.MathMethods]);
        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        // Inputs on which each pair disagrees: unequal operands, and fractions on both sides
        // of zero so Floor/Ceiling and Round/Truncate separate (2.7 rounds up, truncates down).
        var inputs = new Dictionary<string, object[][]>
        {
            ["Lo"] = [[1, 2]],
            ["Hi"] = [[1L, 2]],
            ["LoDouble"] = [[1.0, 2.0]],
            ["HiDecimal"] = [[1m, 2m]],
            ["Down"] = [[2.5]],
            ["UpDecimal"] = [[2.5m]],
            ["Rounded"] = [[2.7]],
            ["Truncated"] = [[2.7m]],
            ["Qualified"] = [[2.5]],
            ["LoSingle"] = [[1f, 2f]],
            ["DownSingle"] = [[2.5f]],
            ["RoundedSingle"] = [[2.7f]],
            ["TruncatedSingle"] = [[2.7f]],
            ["Pages"] = [[7, 2]],
            ["Clamp"] = [[5, 0, 3], [-5, 0, 3], [1, 0, 3]],
        };

        foreach (var m in r.Catalog.Where(m => m.Category == "Math"))
        {
            object? Probe(System.Reflection.Assembly asm, object[] args) =>
                Snippets.Call(asm, "Probe.Api", m.MethodName, args);

            foreach (var args in inputs[m.MethodName])
            {
                await Assert.That(Probe(mutated, args)).IsEqualTo(Probe(pristine, args))
                    .Because($"instrumentation changed inactive behaviour at {m.MethodName}");
            }

            var live = inputs[m.MethodName]
                .Any(a => !Equals(Activation.With(m.Id, () => Probe(mutated, a)), Probe(pristine, a)));
            await Assert.That(live).IsTrue().Because($"swap is catalogued but dead:\n  {m}\n{r.Dump()}");
        }
    }
}
