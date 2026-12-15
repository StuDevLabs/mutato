using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// Comparisons past the primitive numerics: the Comparison row's boundary shift and negation
/// (<c>&lt;</c> → <c>&lt;=</c>, <c>&lt;</c> → <c>&gt;=</c>) on <c>DateTime</c>,
/// <c>DateTimeOffset</c>, <c>TimeSpan</c>, enums, lifted (nullable) operands and user-defined
/// operators, and the same shift on the bound of a relational pattern. What is pinned here:
///
/// 1. <b>Exact rows per method</b> for every operand family.
/// 2. <b>The numeric rows don't move</b> when the gate opens.
/// 3. <b>Only a swap that binds is offered.</b> A user type need only declare <c>&lt;</c> with
///    <c>&gt;</c> and <c>&lt;=</c> with <c>&gt;=</c>, and its <c>&lt;=</c> may return another
///    type; dynamic binds at run time. A pattern bound that empties the pattern
///    (<c>&lt;= 0</c> on a <c>uint</c>) or subsumes a later arm is refused.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class WideComparisonTests
{
    private static readonly GatedOperator[] Gate = [GatedOperator.WideComparisons, GatedOperator.PatternBounds];

    private const string Rules = """
        namespace Probe;

        public enum Level { Low, Mid, High }

        public readonly record struct Money(decimal Amount)
        {
            public static bool operator <(Money a, Money b) => a.Amount < b.Amount;
            public static bool operator >(Money a, Money b) => a.Amount > b.Amount;
            public static bool operator <=(Money a, Money b) => a.Amount <= b.Amount;
            public static bool operator >=(Money a, Money b) => a.Amount >= b.Amount;
        }

        public static class Rules
        {
            public static bool BeforeLimit(int value, int limit) => value < limit;

            public static bool BeforeStart(DateTime now, DateTime start) => now < start;

            public static bool After(DateTimeOffset now, DateTimeOffset start) => now > start;

            public static bool WithinBudget(TimeSpan elapsed, TimeSpan budget) => elapsed <= budget;

            public static bool HasItems(int? count) => count > 0;

            public static bool BeforeEnd(DateTime now, DateTime? end) => now < end;

            public static bool NonEmpty(string? s) => s?.Length > 0;

            public static bool Severe(Level level) => level >= Level.Mid;

            public static bool Affordable(Money price, Money budget) => price <= budget;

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

        // < and > only: <= and >= don't exist.
        public readonly record struct Rank(int Value)
        {
            public static bool operator <(Rank a, Rank b) => a.Value < b.Value;
            public static bool operator >(Rank a, Rank b) => a.Value > b.Value;
        }

        public readonly struct Fuzzy
        {
            public static bool operator <(Fuzzy a, Fuzzy b) => true;
            public static bool operator >(Fuzzy a, Fuzzy b) => false;
            public static Fuzzy operator <=(Fuzzy a, Fuzzy b) => a;
            public static Fuzzy operator >=(Fuzzy a, Fuzzy b) => b;
        }

        public static class Refused
        {
            public static bool Ranked(Rank a, Rank b) => a < b;

            // Fuzzy's <= is not a bool, and the swap to it would not keep the type
            public static bool Fuzzed(Fuzzy a, Fuzzy b) => a < b;

            public static bool Dynamic(dynamic d) => d < 5;

            public static System.Linq.Expressions.Expression<Func<DateTime, bool>> Tree(DateTime t) => d => d < t;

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

    private static IEnumerable<CatalogMutant> ComparisonRows(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "Comparison" && m.DeclaringType == "Probe.Rules");

    [Test]
    public async Task Emits_nothing_new_unless_the_gate_is_open()
    {
        var closed = Snippets.Rewrite(Rules);
        await Assert.That(
                closed
                    .Catalog
                    .Where(m => m.Category == "Comparison" && m.DeclaringType == "Probe.Rules")
                    .Select(m => m.MethodName)
                    .Distinct())
            .IsEquivalentTo(new[] { "BeforeLimit" })
            .Because($"a gated row must never turn itself on (#191)\n{closed.Dump()}");
    }

    [Test]
    public async Task Shifts_and_negates_each_comparison_whose_swap_binds()
    {
        var r = Snippets.Rewrite(Rules, gated: Gate);
        await Snippets.AssertMutatedCompiles(r);

        async Task Expect(string method, params string[] rows) =>
            await Assert.That(ComparisonRows(r, method).Select(m => $"{m.Symbol} => {m.Replacement}").Order().ToArray())
                .IsEquivalentTo(rows.Order().ToArray()).Because(r.Dump());

        await Expect("BeforeLimit", "<  ->  <= => value <= limit", "<  ->  >= => value >= limit");
        await Expect("BeforeStart", "<  ->  <= [time] => now <= start", "<  ->  >= [time] => now >= start");
        await Expect("After", ">  ->  >= [time] => now >= start", ">  ->  <= [time] => now <= start");
        await Expect("WithinBudget", "<=  ->  < [time] => elapsed < budget", "<=  ->  > [time] => elapsed > budget");
        await Expect("HasItems", ">  ->  >= [numeric?] => count >= 0", ">  ->  <= [numeric?] => count <= 0");
        await Expect("BeforeEnd", "<  ->  <= [time?] => now <= end", "<  ->  >= [time?] => now >= end");
        await Expect("NonEmpty", ">  ->  >= [numeric?] => s?.Length >= 0", ">  ->  <= [numeric?] => s?.Length <= 0");
        await Expect("Severe", ">=  ->  > [enum] => level > Level.Mid", ">=  ->  < [enum] => level < Level.Mid");
        await Expect("Affordable", "<=  ->  < [user] => price < budget", "<=  ->  > [user] => price > budget");
        await Expect("InRange", "is >=  ->  is > => > 1000", "is <  ->  is <= => <= 2000");
        await Expect("Positive", "is >  ->  is >= => >= 0");
        await Expect("Grade", "is >=  ->  is > => > 90", "is >=  ->  is > => > 80");
        await Expect("Clamp", "is >  ->  is >= => >= 100", "is <  ->  is <= => <= 0");
    }

    [Test]
    public async Task The_numeric_rows_do_not_move_when_the_gate_opens()
    {
        static string[] Numeric(Rewritten r) => r.In("BeforeLimit")
            .Select(m => $"{m.Category} {m.Symbol} {m.StartLine}:{m.StartColumn} {m.Replacement}")
            .Order().ToArray();

        await Assert.That(Numeric(Snippets.Rewrite(Rules, gated: Gate))).IsEquivalentTo(
            Numeric(Snippets.Rewrite(Rules)));
    }

    [Test]
    public async Task Leaves_alone_every_swap_that_does_not_bind()
    {
        var r = Snippets.Rewrite(Refused, gated: Gate);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "Comparison" && m.DeclaringType == "Probe.Refused"))
            .IsEmpty()
            .Because($"every comparison here is refused\n{r.Dump()}");
    }

    [Test]
    public async Task A_returned_comparison_keeps_its_negation_only_where_comparison_does_not_offer_it()
    {
        var r = Snippets.Rewrite(new Dictionary<string, string> { ["Rules.cs"] = Rules, ["Refused.cs"] = Refused },
            gated: Gate);
        await Snippets.AssertMutatedCompiles(r);

        string[] Negated(string method) =>
            r.In(method).Where(m => m.Category == "Return").Select(m => m.Replacement).ToArray();

        // `a >= b` is `!(a < b)`: the Return row would be its twin.
        await Assert.That(Negated("BeforeStart")).IsEmpty().Because(r.Dump());
        await Assert.That(Negated("Severe")).IsEmpty().Because(r.Dump());
        await Assert.That(Negated("Affordable")).IsEmpty().Because(r.Dump());
        // Lifted: null fails `count > 0` and `count <= 0` alike, but passes `!(count > 0)`.
        await Assert.That(Negated("HasItems")).IsEquivalentTo(new[] { "!(count > 0)" }).Because(r.Dump());
        await Assert.That(Negated("BeforeEnd")).IsEquivalentTo(new[] { "!(now < end)" }).Because(r.Dump());
        // No >= on Rank, and Fuzzy's is no bool: Comparison offers no negation.
        await Assert.That(Negated("Ranked")).IsEquivalentTo(new[] { "!(a < b)" }).Because(r.Dump());
        await Assert.That(Negated("Fuzzed")).IsEquivalentTo(new[] { "!(a < b)" }).Because(r.Dump());
    }

    [Test]
    public async Task Activating_the_mutant_moves_the_boundary()
    {
        var r = Snippets.Rewrite(Rules, gated: Gate);
        var asm = r.LoadMutated();
        var t = new DateTime(2026, 1, 1);
        var shift = ComparisonRows(r, "BeforeStart").Single(m => m.Replacement == "now <= start").Id;
        var lifted = ComparisonRows(r, "HasItems").Single(m => m.Replacement == "count >= 0").Id;
        var bound = ComparisonRows(r, "InRange").Single(m => m.Replacement == "> 1000").Id;

        await Assert.That((bool)Snippets.Call(asm, "Probe.Rules", "BeforeStart", t, t)!).IsFalse();
        await Assert.That(Activation.With(shift, () => (bool)Snippets.Call(asm, "Probe.Rules", "BeforeStart", t, t)!))
            .IsTrue();
        await Assert.That(Activation.With(lifted, () => (bool)Snippets.Call(asm, "Probe.Rules", "HasItems", 0)!))
            .IsTrue();
        await Assert.That(Activation.With(lifted, () => (bool)Snippets.Call(asm, "Probe.Rules", "HasItems", [null])!))
            .IsFalse();
        await Assert.That((bool)Snippets.Call(asm, "Probe.Rules", "InRange", 1000)!).IsTrue();
        await Assert.That(Activation.With(bound, () => (bool)Snippets.Call(asm, "Probe.Rules", "InRange", 1000)!))
            .IsFalse();
    }
}
