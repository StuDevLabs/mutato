using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// Relational-pattern bounds: the Comparison row's boundary shift in its pattern spelling,
/// <c>&gt;= C</c> ↔ <c>&gt; C</c> and <c>&lt;= C</c> ↔ <c>&lt; C</c>, in is-expressions, property
/// patterns, switch arms and case labels, behind <c>--pattern-bounds</c>. What is pinned here:
///
/// 1. <b>Exact rows per site</b>, and none without the gate.
/// 2. <b>A shift that doesn't compile is refused</b>: one that empties the pattern
///    (<c>&lt;= 0</c> on a <c>uint</c>, <c>&gt;= 1 and &lt;= 1</c>), or makes a later arm
///    unreachable (CS8510).
/// 3. <b>A shift an earlier arm makes equivalent is refused</b>: where an earlier arm or case
///    label already takes the constant, the shift changes nothing.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class PatternBoundTests
{
    private static readonly GatedOperator[] Gate = [GatedOperator.PatternBounds];

    private const string Bounds = """
        namespace Probe;

        public readonly record struct Money(decimal Amount);

        public static class Bounds
        {
            public static bool InRange(int code) => code is >= 1000 and < 2000;

            public static bool Positive(Money? m) => m is { Amount: > 0 };

            public static string Grade(int score) => score switch { >= 90 => "A", >= 80 => "B", _ => "C" };

            public static int Clamp(int x)
            {
                switch (x)
                {
                    case > 100: return 100;
                    case < 0: return 0;
                    default: return x;
                }
            }
        }
        """;

    private const string Refused = """
        namespace Probe;

        public static class Refused
        {
            // < 0 on a uint never matches (CS8518)
            public static bool Unsigned(uint u) => u is <= 0;

            // either shift empties the pattern
            public static bool One(int x) => x is >= 1 and <= 1;

            // <= 0 would subsume the 0 arm (CS8510), and the 0 arm takes 0 before >= 0 could
            public static string Sign(int x) => x switch { < 0 => "neg", 0 => "zero", > 0 => "pos" };

            // either shift makes the discard arm unreachable (CS8510)
            public static string Split(int x) => x switch { < 0 => "neg", > 0 => "pos", _ => "zero" };

            // the case 0 label takes 0 before > 0 could
            public static int Cased(int x)
            {
                switch (x)
                {
                    case 0: return 0;
                    case >= 0: return 1;
                    default: return -1;
                }
            }
        }
        """;

    private static IEnumerable<CatalogMutant> BoundRows(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "Comparison");

    [Test]
    public async Task Off_by_default()
    {
        var r = Snippets.Rewrite(Bounds);

        await Assert.That(r.Catalog.Where(m => m.Category == "Comparison")).IsEmpty().Because(r.Dump());
    }

    [Test]
    public async Task Shifts_each_bound_that_binds()
    {
        var r = Snippets.Rewrite(Bounds, gated: Gate);
        await Snippets.AssertMutatedCompiles(r);

        async Task Expect(string method, params string[] rows) =>
            await Assert.That(BoundRows(r, method).Select(m => $"{m.Symbol} => {m.Replacement}").Order().ToArray())
                .IsEquivalentTo(rows.Order().ToArray()).Because(r.Dump());

        await Expect("InRange", "is >=  ->  is > => > 1000", "is <  ->  is <= => <= 2000");
        await Expect("Positive", "is >  ->  is >= => >= 0");
        await Expect("Grade", "is >=  ->  is > => > 90", "is >=  ->  is > => > 80");
        await Expect("Clamp", "is >  ->  is >= => >= 100", "is <  ->  is <= => <= 0");
    }

    [Test]
    public async Task Leaves_alone_every_shift_that_does_not_bind_or_changes_nothing()
    {
        var r = Snippets.Rewrite(Refused, gated: Gate);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "Comparison")).IsEmpty()
            .Because($"every bound here is refused\n{r.Dump()}");
    }

    [Test]
    public async Task Activating_the_mutant_moves_the_bound()
    {
        var r = Snippets.Rewrite(Bounds, gated: Gate);
        var asm = r.LoadMutated();
        var lower = BoundRows(r, "InRange").Single(m => m.Replacement == "> 1000").Id;
        var grade = BoundRows(r, "Grade").Single(m => m.Replacement == "> 90").Id;

        await Assert.That((bool)Snippets.Call(asm, "Probe.Bounds", "InRange", 1000)!).IsTrue();
        await Assert.That(Activation.With(lower, () => (bool)Snippets.Call(asm, "Probe.Bounds", "InRange", 1000)!))
            .IsFalse();
        await Assert.That(Activation.With(grade, () => (string)Snippets.Call(asm, "Probe.Bounds", "Grade", 90)!))
            .IsEqualTo("B");
    }
}
