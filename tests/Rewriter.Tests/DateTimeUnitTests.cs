using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// <c>DateTime</c>/<c>TimeSpan</c> unit swaps (#420), category <c>DateTime</c>: the instance
/// adders on <c>System.DateTime</c> and <c>System.DateTimeOffset</c>
/// (<c>AddDays↔AddHours</c>, <c>AddMinutes↔AddSeconds</c>, <c>AddMilliseconds→AddSeconds</c>,
/// <c>AddYears↔AddMonths</c>) and the static <c>TimeSpan</c> factories
/// (<c>FromDays↔FromHours</c>, <c>FromMinutes↔FromSeconds</c>,
/// <c>FromMilliseconds→FromSeconds</c>). Entry for entry the F# front-end's row 17. Opt-in
/// behind <c>--date-time-units</c> after its corpus measurement (docs/wayfinder/MATH-DATETIME-SWAPS.md). Pinned:
///
/// 1. <b>Families never cross.</b> The float-taking adders pair among themselves and the
///    int-taking <c>AddYears</c>/<c>AddMonths</c> pair with each other, so <c>AddMonths</c> is
///    never offered a float-taking sibling.
/// 2. <b>Every offered mutant compiles.</b> net9's integer <c>TimeSpan.From*</c> overloads are
///    swapped only where the sibling has the same parameter list (<c>FromDays(int)</c> ↔
///    <c>FromHours(int)</c>); the multi-unit forms (<c>FromDays(int, int, …)</c>) have no twin.
/// 3. <b>No provable equivalent.</b> Zero of any unit is zero of every other, so a constant
///    zero argument is refused; so is a discarded result (<c>t.AddDays(1);</c>).
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class DateTimeUnitTests
{
    private const string Units = """
        namespace Probe;

        public static class Api
        {
            public static DateTime Days(DateTime t, double n) => t.AddDays(n);
            public static DateTime Hours(DateTime t) => t.AddHours(2);
            public static DateTime Minutes(DateTime t) => t.AddMinutes(1.5);
            public static DateTime Seconds(DateTime t, double n) => t.AddSeconds(n);
            public static DateTime Millis(DateTime t) => t.AddMilliseconds(500);
            public static DateTime Years(DateTime t, int n) => t.AddYears(n);
            public static DateTime Months(DateTime t) => t.AddMonths(3);
            public static DateTimeOffset OffsetDays(DateTimeOffset t) => t.AddDays(1);
            public static DateTimeOffset OffsetMonths(DateTimeOffset t) => t.AddMonths(1);
            public static TimeSpan SpanDays(double n) => TimeSpan.FromDays(n);
            public static TimeSpan SpanHours(double n) => TimeSpan.FromHours(n);
            public static TimeSpan SpanMinutes(double n) => TimeSpan.FromMinutes(n);
            public static TimeSpan SpanSeconds(double n) => TimeSpan.FromSeconds(n);
            public static TimeSpan SpanMillis(double n) => TimeSpan.FromMilliseconds(n);

            // net9's integer overloads: each has a same-signature sibling
            public static TimeSpan IntDays(int n) => TimeSpan.FromDays(n);
            public static TimeSpan IntHours(int n) => TimeSpan.FromHours(n);
            public static TimeSpan LongMinutes(long n) => TimeSpan.FromMinutes(n);
            public static TimeSpan LongSeconds(long n) => TimeSpan.FromSeconds(n);

            // a chain: one row per call, each replacement the ORIGINAL with one name changed
            public static DateTime Chain(DateTime t) => t.AddDays(1).AddHours(2);
        }
        """;

    private const string Untouched = """
        namespace Probe;

        public readonly struct Stamp
        {
            public Stamp AddDays(double n) => this;
            public Stamp AddMonths(int n) => this;
        }

        public static class Excluded
        {
            // a user type with the same method names
            public static Stamp UserDays(Stamp s) => s.AddDays(1);
            public static Stamp UserMonths(Stamp s) => s.AddMonths(1);

            // not in the table
            public static DateTime Ticks(DateTime t) => t.AddTicks(5);
            public static DateTime Micros(DateTime t) => t.AddMicroseconds(5);
            public static TimeSpan SpanTicks(long n) => TimeSpan.FromTicks(n);
            public static TimeSpan Plus(TimeSpan a, TimeSpan b) => a.Add(b);
            public static DateTime Now() => DateTime.Now;

            // DateOnly is a different type, and its AddDays takes an int
            public static DateOnly DateDays(DateOnly d) => d.AddDays(1);
            public static DateOnly DateMonths(DateOnly d) => d.AddMonths(1);

            // the multi-unit factories have no same-signature sibling
            public static TimeSpan DaysAndHours(int d, int h) => TimeSpan.FromDays(d, h);
            public static TimeSpan HoursAndMinutes(int h, long m) => TimeSpan.FromHours(h, m);
            public static TimeSpan MillisAndMicros(long ms, long us) => TimeSpan.FromMilliseconds(ms, us);

            // a named argument keeps its name, and AddMonths' parameter is `months`, not `value`
            public static DateTime NamedYears(DateTime t, int n) => t.AddYears(value: n);
            public static DateTime NamedMonths(DateTime t, int n) => t.AddMonths(months: n);

            // zero of one unit is zero of every unit
            public static DateTime NoDays(DateTime t) => t.AddDays(0);
            public static DateTime NoMonths(DateTime t) => t.AddMonths(0);
            public static TimeSpan NoSeconds() => TimeSpan.FromSeconds(0.0);
            public static TimeSpan NoMinutes() => TimeSpan.FromMinutes(0);

            // a discarded result: a ternary is not a statement (CS0201), and nothing reads it
            public static void Discarded(DateTime t) { t.AddDays(1); }

            // inside a ?. chain the receiver is a member binding
            public static DateTime? Lifted(DateTime? t) => t?.AddDays(1);
        }
        """;

    private static string[] Rows(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "DateTime").Select(m => $"{m.Symbol} => {m.Replacement}").ToArray();

    [Test]
    public async Task Gate_closed_emits_no_DateTime_rows()
    {
        var closed = Snippets.Rewrite(Units);
        await Assert.That(closed.Catalog.Where(m => m.Category == "DateTime")).IsEmpty().Because(closed.Dump());

        var open = Snippets.Rewrite(Units, gated: [GatedOperator.DateTimeUnits]);
        await Assert.That(open.Catalog.Where(m => m.Category == "DateTime")).IsNotEmpty();

        static string[] Shipped(Rewritten r) => r.Catalog.Where(m => m.Category != "DateTime")
            .Select(m => $"{m.MethodName} {m.Category} {m.Symbol} => {m.Replacement}").Order().ToArray();

        await Assert.That(Shipped(open)).IsEquivalentTo(Shipped(closed));
    }

    [Test]
    public async Task Swaps_each_unit_for_its_sibling_within_its_family()
    {
        var r = Snippets.Rewrite(Units, gated: [GatedOperator.DateTimeUnits]);
        await Snippets.AssertMutatedCompiles(r);

        var expected = new Dictionary<string, string[]>
        {
            ["Days"] = ["AddDays() -> AddHours() => t.AddHours(n)"],
            ["Hours"] = ["AddHours() -> AddDays() => t.AddDays(2)"],
            ["Minutes"] = ["AddMinutes() -> AddSeconds() => t.AddSeconds(1.5)"],
            ["Seconds"] = ["AddSeconds() -> AddMinutes() => t.AddMinutes(n)"],
            ["Millis"] = ["AddMilliseconds() -> AddSeconds() => t.AddSeconds(500)"],
            ["Years"] = ["AddYears() -> AddMonths() => t.AddMonths(n)"],
            ["Months"] = ["AddMonths() -> AddYears() => t.AddYears(3)"],
            ["OffsetDays"] = ["AddDays() -> AddHours() => t.AddHours(1)"],
            ["OffsetMonths"] = ["AddMonths() -> AddYears() => t.AddYears(1)"],
            ["SpanDays"] = ["FromDays() -> FromHours() => TimeSpan.FromHours(n)"],
            ["SpanHours"] = ["FromHours() -> FromDays() => TimeSpan.FromDays(n)"],
            ["SpanMinutes"] = ["FromMinutes() -> FromSeconds() => TimeSpan.FromSeconds(n)"],
            ["SpanSeconds"] = ["FromSeconds() -> FromMinutes() => TimeSpan.FromMinutes(n)"],
            ["SpanMillis"] = ["FromMilliseconds() -> FromSeconds() => TimeSpan.FromSeconds(n)"],
            ["IntDays"] = ["FromDays() -> FromHours() => TimeSpan.FromHours(n)"],
            ["IntHours"] = ["FromHours() -> FromDays() => TimeSpan.FromDays(n)"],
            ["LongMinutes"] = ["FromMinutes() -> FromSeconds() => TimeSpan.FromSeconds(n)"],
            ["LongSeconds"] = ["FromSeconds() -> FromMinutes() => TimeSpan.FromMinutes(n)"],
            ["Chain"] =
            [
                "AddHours() -> AddDays() => t.AddDays(1).AddDays(2)",
                "AddDays() -> AddHours() => t.AddHours(1)",
            ],
        };

        foreach (var (method, rows) in expected)
        {
            await Assert.That(Rows(r, method).Order().ToArray()).IsEquivalentTo(rows.Order().ToArray())
                .Because($"{method}\n{r.Dump()}");
        }

        await Assert.That(r.Catalog.Count(m => m.Category == "DateTime"))
            .IsEqualTo(expected.Values.Sum(v => v.Length)).Because(r.Dump());
    }

    [Test]
    public async Task Leaves_alone_look_alikes_unpaired_overloads_zero_and_unspellable_sites()
    {
        var r = Snippets.Rewrite(Untouched, gated: [GatedOperator.DateTimeUnits]);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "DateTime")).IsEmpty()
            .Because($"none of these is a swappable, observable unit call\n{r.Dump()}");
    }

    [Test]
    public async Task Each_swap_is_inert_at_baseline_and_live_when_selected()
    {
        var r = Snippets.Rewrite(Units, gated: [GatedOperator.DateTimeUnits]);
        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        var t = new DateTime(2020, 1, 15, 12, 0, 0);
        var o = new DateTimeOffset(t, TimeSpan.Zero);
        var inputs = new Dictionary<string, object[]>
        {
            ["Days"] = [t, 2.0],
            ["Hours"] = [t],
            ["Minutes"] = [t],
            ["Seconds"] = [t, 2.0],
            ["Millis"] = [t],
            ["Years"] = [t, 2],
            ["Months"] = [t],
            ["OffsetDays"] = [o],
            ["OffsetMonths"] = [o],
            ["SpanDays"] = [2.0],
            ["SpanHours"] = [2.0],
            ["SpanMinutes"] = [2.0],
            ["SpanSeconds"] = [2.0],
            ["SpanMillis"] = [2.0],
            ["IntDays"] = [2],
            ["IntHours"] = [2],
            ["LongMinutes"] = [2L],
            ["LongSeconds"] = [2L],
            ["Chain"] = [t],
        };

        foreach (var m in r.Catalog.Where(m => m.Category == "DateTime"))
        {
            object? Probe(System.Reflection.Assembly asm) =>
                Snippets.Call(asm, "Probe.Api", m.MethodName, inputs[m.MethodName]);

            await Assert.That(Probe(mutated)).IsEqualTo(Probe(pristine))
                .Because($"instrumentation changed inactive behaviour at {m.MethodName}");
            await Assert.That(Activation.With(m.Id, () => Probe(mutated))).IsNotEqualTo(Probe(pristine))
                .Because($"swap is catalogued but dead:\n  {m}\n{r.Dump()}");
        }
    }
}
