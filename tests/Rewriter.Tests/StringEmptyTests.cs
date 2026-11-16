namespace Rewriter.Tests;

/// <summary>
/// <c>string.Empty</c> (#528): String's <c>""</c> row, extended to the field spelling of the
/// same value. <c>"" -> "Mutato mutato mutato!"</c> has shipped since the String operator
/// did; <c>string.Empty</c> got nothing, because it is a member access and not a literal. So
/// <c>return "";</c> and <c>return string.Empty;</c> were scored differently for the same
/// code. What is pinned here:
///
/// 1. <b>It is closed by default</b> (#191), and no shipped row moves when the gate opens.
/// 2. <b>Exact rows per method</b> for every context the corpus holds it in: returns, the
///    <c>??</c> default, both arms of <c>?:</c>, switch arms, comparisons, arguments,
///    initialisers, interpolation holes, and every spelling that binds to the field.
/// 3. <b>The same carve-outs as <c>""</c></b>: a message argument of an exception
///    constructor, a log call or a <c>Debug</c> write gets no mutant.
/// 4. <b>The refusals compile.</b> <c>string.Empty</c> is a static readonly field, not a
///    constant, so no constant context can hold it. The shapes left are the ones a literal
///    never reaches: <c>nameof</c>, a <c>ref</c> / <c>in</c> slot, an expression tree, and
///    other types' <c>Empty</c>.
/// 5. <b>A data table treats it as data</b>, as it treats <c>""</c>.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class StringEmptyTests
{
    private const string Mutated = """
        namespace Probe;

        public sealed class Item
        {
            public string Name { get; set; } = string.Empty;

            private string _label = string.Empty;

            public string Label => _label;
        }

        public static class Api
        {
            private static readonly string Fallback = string.Empty;

            public static string Returned(bool ok)
            {
                if (!ok)
                {
                    return string.Empty;
                }

                return "ok";
            }

            public static string Bodied() => String.Empty;

            public static string Qualified() => System.String.Empty;

            public static string Defaulted(string? s) => s ?? string.Empty;

            public static string Chosen(bool b, string s) => b ? s : string.Empty;

            public static string Armed(int n) => n switch { 0 => string.Empty, _ => "many" };

            public static bool Blank(string s) => s == string.Empty;

            public static bool Same(string s) => s.Equals(string.Empty);

            public static string Stripped(string s) => s.Replace("-", string.Empty);

            public static int Length() => string.Empty.Length;

            public static string Local()
            {
                var s = string.Empty;
                return s + "!";
            }

            public static string Holed(int n) => $"{n}{string.Empty}";

            public static System.Text.StringBuilder Handled(System.Text.StringBuilder sb) => sb.Append($"<{string.Empty}>");

            public static int Spanned() => Count(string.Empty);

            private static int Count(ReadOnlySpan<char> s) => s.Length;

            public static object Boxed() => string.Empty;

            public static Item Built() => new Item { Name = string.Empty };

            public static Func<string> Lambda() => () => string.Empty;

            public static string Static() => Fallback;
        }
        """;

    private const string Refused = """
        using System.Diagnostics;
        using System.Diagnostics.CodeAnalysis;
        using Microsoft.Extensions.Logging;

        namespace Probe;

        public sealed class Refusals
        {
            private readonly ILogger _log;

            public Refusals(ILogger log) => _log = log;

            /// <summary>See <see cref="string.Empty"/>.</summary>
            public string Named() => nameof(string.Empty);

            public string NamedMember() => nameof(string.Empty.Length);

            public void Thrown(string s)
            {
                if (s.Length > 3)
                {
                    throw new ArgumentException(string.Empty, nameof(s));
                }
            }

            public void Logged() => _log.LogInformation(string.Empty);

            public void Written() => Debug.WriteLine(string.Empty);

            public void Asserted(string s) => Debug.Assert(s != string.Empty, string.Empty);

            private static int Len(in string s) => s.Length;

            public int ByIn() => Len(in string.Empty);

            public static ref readonly string ByRef() => ref string.Empty;

            public int RefLocal()
            {
                ref readonly string r = ref string.Empty;
                return r.Length;
            }

            public System.Linq.Expressions.Expression<Func<string>> Tree() => () => string.Empty;

            // other types' Empty is not a string
            public Guid NoGuid() => Guid.Empty;

            public EventArgs NoArgs() => EventArgs.Empty;

            [ExcludeFromCodeCoverage]
            public string Excluded() => string.Empty;
        }
        """;

    private const string Table = """
        namespace Probe;

        public static class Words
        {
            private static readonly string[] Stop = new[]
            {
                string.Empty, "a", "an", "and", "the", "of", "to", "in", "on",
            };

            public static bool IsStop(string w) => Array.IndexOf(Stop, w) >= 0;
        }
        """;

    private static IEnumerable<Mutant> EmptyRows(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "String" && m.Symbol.Contains("Empty"));

    [Test]
    public async Task Emits_nothing_unless_the_gate_is_open()
    {
        var closed = Snippets.Rewrite(Mutated);
        await Assert.That(closed.Catalog.Where(m => m.Symbol.Contains("Empty"))).IsEmpty()
            .Because($"a gated row must never turn itself on (#191)\n{closed.Dump()}");

        var open = Snippets.Rewrite(Mutated, stringEmpty: true);
        await Assert.That(open.Catalog.Where(m => m.Symbol.Contains("Empty"))).IsNotEmpty();
    }

    [Test]
    public async Task Mutates_string_Empty_wherever_a_literal_would_be_mutated()
    {
        var r = Snippets.Rewrite(Mutated, stringEmpty: true);
        await Snippets.AssertMutatedCompiles(r);

        async Task Expect(string method, params string[] symbols) =>
            await Assert.That(EmptyRows(r, method).Select(m => $"{m.Symbol} => {m.Replacement}").ToArray())
                .IsEquivalentTo(symbols.Select(s => $"{s} -> \"Mutato mutato mutato!\" => \"Mutato mutato mutato!\""))
                .Because(r.Dump());

        await Expect("Returned", "string.Empty");
        await Expect("Bodied", "String.Empty");
        await Expect("Qualified", "System.String.Empty");
        await Expect("Defaulted", "string.Empty");
        await Expect("Chosen", "string.Empty");
        await Expect("Armed", "string.Empty");
        await Expect("Blank", "string.Empty");
        await Expect("Same", "string.Empty");
        await Expect("Stripped", "string.Empty");
        await Expect("Length", "string.Empty");
        await Expect("Local", "string.Empty");
        await Expect("Holed", "string.Empty");
        await Expect("Handled", "string.Empty");
        await Expect("Spanned", "string.Empty");
        await Expect("Boxed", "string.Empty");
        await Expect("Built", "string.Empty");
        await Expect("Lambda", "string.Empty");

        // Initialisers: the instance property and field (constructor), and the static field (.cctor).
        await Assert.That(r.Catalog.Count(m => m.Category == "String" && m.Symbol.StartsWith("string.Empty", StringComparison.Ordinal)
                && m.DeclaringType == "Probe.Item")).IsEqualTo(2).Because(r.Dump());
        await Assert.That(r.Catalog.Count(m => m.Category == "String" && m.Symbol.StartsWith("string.Empty", StringComparison.Ordinal)
                && m.MethodName == ".cctor")).IsEqualTo(1).Because(r.Dump());
    }

    [Test]
    public async Task No_shipped_row_moves_when_the_gate_opens()
    {
        static string[] Shipped(Rewritten r) => r.Catalog
            .Where(m => !m.Symbol.Contains("Empty"))
            .Select(m => $"{m.MethodName} {m.Category} {m.Symbol} {m.StartLine}:{m.StartColumn} {m.Replacement}")
            .Order().ToArray();

        await Assert.That(Shipped(Snippets.Rewrite(Mutated, stringEmpty: true)))
            .IsEquivalentTo(Shipped(Snippets.Rewrite(Mutated)));
    }

    [Test]
    public async Task Leaves_alone_every_shape_a_literal_is_carved_from_or_never_reaches()
    {
        var r = Snippets.Rewrite(Refused, stringEmpty: true);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "String")).IsEmpty()
            .Because($"every string.Empty here is refused\n{r.Dump()}");
    }

    [Test]
    public async Task A_data_table_counts_it_as_data()
    {
        var closed = Snippets.Rewrite(Table);
        await Assert.That(closed.Catalog.Where(m => m.Category == "DataTable")).IsEmpty()
            .Because("closed, string.Empty is not a data entry, so the table mutates per element\n" + closed.Dump());

        var open = Snippets.Rewrite(Table, stringEmpty: true);
        await Snippets.AssertMutatedCompiles(open);
        await Assert.That(open.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(1).Because(open.Dump());
        await Assert.That(open.Catalog.Where(m => m.Category == "String")).IsEmpty().Because(open.Dump());

        var detail = Snippets.Rewrite(Table, stringEmpty: true, dataDetail: true);
        await Snippets.AssertMutatedCompiles(detail);
        await Assert.That(detail.Catalog.Count(m => m.Category == "String" && m.Data)).IsEqualTo(9)
            .Because(detail.Dump());
    }

    [Test]
    public async Task Activating_the_mutant_returns_the_marker()
    {
        var r = Snippets.Rewrite(Mutated, stringEmpty: true);
        var asm = r.LoadMutated();
        var returned = EmptyRows(r, "Returned").Single().Id;
        var defaulted = EmptyRows(r, "Defaulted").Single().Id;

        await Assert.That((string)Snippets.Call(asm, "Probe.Api", "Returned", false)!).IsEqualTo("");
        await Assert.That(Activation.With(returned, () => (string)Snippets.Call(asm, "Probe.Api", "Returned", false)!))
            .IsEqualTo("Mutato mutato mutato!");
        await Assert.That(Activation.With(defaulted, () => (string)Snippets.Call(asm, "Probe.Api", "Defaulted", (object?)null)!))
            .IsEqualTo("Mutato mutato mutato!");
    }
}
