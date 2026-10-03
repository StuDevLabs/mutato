using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Rewriter.Tests;

/// <summary>
/// String-method swap (#410): <c>StartsWith↔EndsWith</c>, <c>ToUpper↔ToLower</c> (and the
/// <c>Invariant</c> pair), <c>TrimStart↔TrimEnd</c>, <c>PadLeft↔PadRight</c>,
/// <c>IndexOf↔LastIndexOf</c>, on real <c>System.String</c> instance calls only. It rides the
/// generalised sibling swap (<see cref="SiblingSwap"/>), so three things are pinned:
///
/// 1. <b>It is closed by default.</b> A gated row must never turn itself on (#191).
/// 2. <b>Only the BCL method moves.</b> A user-defined <c>StartsWith</c>, a string extension,
///    and the span overloads on <c>MemoryExtensions</c> are different methods with the same
///    name; none of them is touched.
/// 3. <b>Every offered mutant compiles.</b> The sibling must exist for the RESOLVED overload,
///    parameter for parameter, and return what the original returns. net10's
///    <c>IndexOf(char, StringComparison)</c> has no <c>LastIndexOf</c> twin, which makes it
///    the live refusal. The shapes a name swap cannot survive syntactically (a call inside a
///    <c>?.</c> chain, a discarded result in statement position) are compiled too.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class StringMethodTests
{
    private const string Strings = """
        namespace Probe;

        public static class Api
        {
            public static bool Starts(string s) => s.StartsWith("ab");
            public static bool StartsOrdinal(string s) => s.StartsWith("ab", StringComparison.Ordinal);
            public static bool StartsChar(string s) => s.StartsWith('a');
            public static bool Ends(string s) => s.EndsWith("z");
            public static string Upper(string s) => s.ToUpper();
            public static string UpperCulture(string s) => s.ToUpper(System.Globalization.CultureInfo.InvariantCulture);
            public static string Lower(string s) => s.ToLower();
            public static string UpperInvariant(string s) => s.ToUpperInvariant();
            public static string LowerInvariant(string s) => s.ToLowerInvariant();
            public static string TrimLeading(string s) => s.TrimStart();
            public static string TrimLeadingChars(string s) => s.TrimStart('0', 'x');
            public static string TrimTrailing(string s) => s.TrimEnd('/');
            public static string PadLeading(string s) => s.PadLeft(5);
            public static string PadTrailing(string s) => s.PadRight(5, '.');
            public static int Index(string s) => s.IndexOf('.');
            public static int IndexFrom(string s) => s.IndexOf("ab", 1);
            public static int LastIndex(string s) => s.LastIndexOf("/", StringComparison.Ordinal);

            // a receiver that is an expression, not a name — the swap is still one token
            public static bool Chained(string s) => s.Trim().ToLowerInvariant().StartsWith("x");
        }
        """;

    // Shapes the operator must NOT touch: same method NAME, different METHOD, or a swap
    // that cannot be spelled at the site.
    private const string Untouched = """
        namespace Probe;

        public sealed class Route
        {
            private readonly string _path;
            public Route(string path) { _path = path; }

            // a user-defined StartsWith on a non-string receiver
            public bool StartsWith(string prefix) => _path.Length >= prefix.Length;
            public string ToUpper() => _path;
        }

        public static class StringExtras
        {
            // a user extension ON string, same name as the BCL method
            public static bool StartsWith(this string s, int length) => s.Length >= length;
        }

        public static class Excluded
        {
            public static bool UserMethod(Route r) => r.StartsWith("/api");
            public static string UserUpper(Route r) => r.ToUpper();
            public static bool UserExtension(string s) => s.StartsWith(3);

            // MemoryExtensions, not System.String
            public static bool Span(string s) => s.AsSpan().StartsWith("ab");
            public static int SpanIndex(string s) => s.AsSpan().IndexOf('a');

            // the resolved overload has no LastIndexOf twin on net10
            public static int NoSibling(string s) => s.IndexOf('a', StringComparison.Ordinal);

            // inside a ?. chain the call's receiver is a member BINDING, and a ternary
            // cannot carry one out of the chain
            public static string? Conditional(string? s) => s?.Trim().ToUpper();
            public static string? Bound(string? s) => s?.ToUpper();

            // a discarded result: a ternary is not a statement (CS0201)
            public static void Discarded(string s) { s.ToUpper(); }
        }
        """;

    private static string[] Rows(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "StringMethod").Select(m => $"{m.Symbol} => {m.Replacement}").ToArray();

    [Test]
    public async Task Emits_nothing_unless_the_gate_is_open()
    {
        var closed = Snippets.Rewrite(Strings);
        await Assert.That(closed.Catalog.Where(m => m.Category == "StringMethod")).IsEmpty()
            .Because($"a gated row must never turn itself on (#191)\n{closed.Dump()}");

        var open = Snippets.Rewrite(Strings, stringMethods: true);
        await Assert.That(open.Catalog.Where(m => m.Category == "StringMethod")).IsNotEmpty();
    }

    [Test]
    public async Task Swaps_each_string_method_for_its_sibling()
    {
        var r = Snippets.Rewrite(Strings, stringMethods: true);
        await Snippets.AssertMutatedCompiles(r);

        var expected = new Dictionary<string, string[]>
        {
            ["Starts"] = ["StartsWith() -> EndsWith() => s.EndsWith(\"ab\")"],
            ["StartsOrdinal"] = ["StartsWith() -> EndsWith() => s.EndsWith(\"ab\", StringComparison.Ordinal)"],
            ["StartsChar"] = ["StartsWith() -> EndsWith() => s.EndsWith('a')"],
            ["Ends"] = ["EndsWith() -> StartsWith() => s.StartsWith(\"z\")"],
            ["Upper"] = ["ToUpper() -> ToLower() => s.ToLower()"],
            ["UpperCulture"] = ["ToUpper() -> ToLower() => s.ToLower(System.Globalization.CultureInfo.InvariantCulture)"],
            ["Lower"] = ["ToLower() -> ToUpper() => s.ToUpper()"],
            ["UpperInvariant"] = ["ToUpperInvariant() -> ToLowerInvariant() => s.ToLowerInvariant()"],
            ["LowerInvariant"] = ["ToLowerInvariant() -> ToUpperInvariant() => s.ToUpperInvariant()"],
            ["TrimLeading"] = ["TrimStart() -> TrimEnd() => s.TrimEnd()"],
            ["TrimLeadingChars"] = ["TrimStart() -> TrimEnd() => s.TrimEnd('0', 'x')"],
            ["TrimTrailing"] = ["TrimEnd() -> TrimStart() => s.TrimStart('/')"],
            ["PadLeading"] = ["PadLeft() -> PadRight() => s.PadRight(5)"],
            ["PadTrailing"] = ["PadRight() -> PadLeft() => s.PadLeft(5, '.')"],
            ["Index"] = ["IndexOf() -> LastIndexOf() => s.LastIndexOf('.')"],
            ["IndexFrom"] = ["IndexOf() -> LastIndexOf() => s.LastIndexOf(\"ab\", 1)"],
            ["LastIndex"] = ["LastIndexOf() -> IndexOf() => s.IndexOf(\"/\", StringComparison.Ordinal)"],
            // one row per call in the chain; each replacement is the ORIGINAL chain with one
            // name changed, never another mutant's schema
            ["Chained"] =
            [
                "StartsWith() -> EndsWith() => s.Trim().ToLowerInvariant().EndsWith(\"x\")",
                "ToLowerInvariant() -> ToUpperInvariant() => s.Trim().ToUpperInvariant()",
            ],
        };

        foreach (var (method, rows) in expected)
        {
            await Assert.That(Rows(r, method).Order().ToArray()).IsEquivalentTo(rows.Order().ToArray())
                .Because($"{method}\n{r.Dump()}");
        }

        await Assert.That(r.Catalog.Count(m => m.Category == "StringMethod"))
            .IsEqualTo(expected.Values.Sum(v => v.Length)).Because(r.Dump());
    }

    [Test]
    public async Task Leaves_alone_look_alikes_unpaired_overloads_and_unspellable_sites()
    {
        var r = Snippets.Rewrite(Untouched, stringMethods: true);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "StringMethod")).IsEmpty()
            .Because($"none of these is a swappable System.String call\n{r.Dump()}");
    }

    [Test]
    public async Task Each_swap_is_inert_at_baseline_and_live_when_selected()
    {
        var r = Snippets.Rewrite(Strings, stringMethods: true);
        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        // Between them, inputs on which every pair disagrees: different first and last
        // characters, mixed case, trimmable characters at one end only, and searched-for
        // substrings that occur twice.
        string[] inputs = ["ab0x.abXz/", "/ab.ab.x/", "abz", " abz ", "0xab/", "Xab", "abx"];

        foreach (var m in r.Catalog.Where(m => m.Category == "StringMethod"))
        {
            object? Probe(System.Reflection.Assembly asm, string input) =>
                Snippets.Call(asm, "Probe.Api", m.MethodName, input);

            foreach (var input in inputs)
            {
                await Assert.That(Probe(mutated, input)).IsEqualTo(Probe(pristine, input))
                    .Because($"instrumentation changed inactive behaviour at {m.MethodName}({input})");
            }

            var live = inputs.Any(i => !Equals(Activation.With(m.Id, () => Probe(mutated, i)), Probe(pristine, i)));
            await Assert.That(live).IsTrue().Because($"swap is catalogued but dead:\n  {m}\n{r.Dump()}");
        }
    }

    [Test]
    public async Task Linq_swaps_are_untouched_by_the_gate()
    {
        // The sibling swap is one mechanism now; opening the string row must not move a
        // single Linq row (RewriteParityTests pins the Linq set itself).
        const string Mixed = """
            namespace Probe;

            public static class Api
            {
                public static int FirstBig(int[] xs) => xs.First(x => x > 10);
                public static bool Any(string[] xs) => xs.Any(x => x.StartsWith("a"));
            }
            """;

        string[] Linq(Rewritten r) => r.Catalog.Where(m => m.Category == "Linq")
            .Select(m => $"{m.MethodName} {m.Symbol} => {m.Replacement}").ToArray();

        var off = Snippets.Rewrite(Mixed);
        var on = Snippets.Rewrite(Mixed, stringMethods: true);
        await Snippets.AssertMutatedCompiles(on);

        await Assert.That(Linq(on)).IsEquivalentTo(Linq(off)).Because(on.Dump());
        await Assert.That(Rows(on, "Any")).IsEquivalentTo(new[] { "StartsWith() -> EndsWith() => x.EndsWith(\"a\")" })
            .Because(on.Dump());
    }
}

/// <summary>
/// The generalised sibling swap's lookup, driven with tables the shipped set does not
/// carry yet. The string row (#410) exercises instance methods end to end; static pairs
/// keyed by containing type (<c>Math</c> #419, <c>DateTime</c>/<c>TimeSpan</c> #420) are
/// meant to be table rows and nothing more, so the rule they will rely on — kind, exact
/// parameter list, unchanged result type — is pinned here against the real BCL symbols.
/// </summary>
public class SiblingSwapTests
{
    private const string Calls = """
        namespace Probe;

        public static class Api
        {
            public static int Lo(int a, int b) => Math.Min(a, b);
            public static double Down(double x) => Math.Floor(x);
            public static double RoundTo(double x) => Math.Round(x, 2);
            public static double Round(double x) => Math.Round(x);
            public static int Find(string s) => s.IndexOf("a");
        }
        """;

    private static IMethodSymbol Call(Rewritten r, string method)
    {
        var tree = r.Pristine.SyntaxTrees.First(t => t.FilePath.EndsWith("Snippet.cs"));
        var model = r.Pristine.GetSemanticModel(tree);
        var decl = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == method);
        var call = decl.DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
        return (IMethodSymbol)model.GetSymbolInfo(call).Symbol!;
    }

    private static readonly SiblingTable MathTable = new("System.Math", SiblingKind.Static, "Math",
        new Dictionary<string, string[]> { ["Min"] = ["Max"], ["Floor"] = ["Ceiling"], ["Round"] = ["Truncate"] });

    [Test]
    public async Task A_static_pair_keyed_by_containing_type_is_a_table_row()
    {
        var r = Snippets.Rewrite(Calls);

        await Assert.That(SiblingSwap.Find(Call(r, "Lo"), [MathTable])?.Sibling).IsEqualTo("Max");
        await Assert.That(SiblingSwap.Find(Call(r, "Down"), [MathTable])?.Sibling).IsEqualTo("Ceiling");
        await Assert.That(SiblingSwap.Find(Call(r, "Lo"), [MathTable])?.Table.Category).IsEqualTo("Math");
    }

    [Test]
    public async Task An_overload_with_no_matching_sibling_is_refused()
    {
        var r = Snippets.Rewrite(Calls);

        // Truncate(double) exists; Truncate(double, int) does not. The pair is closed only
        // at one argument, so it fires there and nowhere else.
        await Assert.That(SiblingSwap.Find(Call(r, "Round"), [MathTable])?.Sibling).IsEqualTo("Truncate");
        await Assert.That(SiblingSwap.Find(Call(r, "RoundTo"), [MathTable])).IsNull();
    }

    [Test]
    public async Task The_kind_and_the_containing_type_both_have_to_match()
    {
        var r = Snippets.Rewrite(Calls);

        var instanceMath = MathTable with { Kind = SiblingKind.Instance };
        await Assert.That(SiblingSwap.Find(Call(r, "Lo"), [instanceMath])).IsNull();

        var otherType = MathTable with { ContainingType = "System.MathF" };
        await Assert.That(SiblingSwap.Find(Call(r, "Lo"), [otherType])).IsNull();
    }

    [Test]
    public async Task A_swap_that_would_change_the_result_type_is_refused()
    {
        var r = Snippets.Rewrite(Calls);

        // Contains(string) takes exactly what IndexOf(string) takes, and returns bool.
        var resultChanging = new SiblingTable("System.String", SiblingKind.Instance, "StringMethod",
            new Dictionary<string, string[]> { ["IndexOf"] = ["Contains", "LastIndexOf"] });
        await Assert.That(SiblingSwap.Find(Call(r, "Find"), [resultChanging])?.Sibling).IsEqualTo("LastIndexOf");

        var onlyResultChanging = resultChanging with { Swaps = new Dictionary<string, string[]> { ["IndexOf"] = ["Contains"] } };
        await Assert.That(SiblingSwap.Find(Call(r, "Find"), [onlyResultChanging])).IsNull();
    }
}
