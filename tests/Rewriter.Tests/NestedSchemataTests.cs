namespace Rewriter.Tests;

/// <summary>
/// A mutant's arm holds no other mutant's schema outside its lambdas (E537). An arm's eager
/// code runs only while its own mutant is active, so the schemata nested in its operands
/// would take their original branch there anyway; copying them made a chain of n mutated
/// operators double n times (Shouldly's IsRtlChar: 1.9 MB of IL, 0.8 s to JIT, a hard kill
/// in every fresh worker that reached it).
/// Pinned: the woven size grows polynomially with the chain, and every mutant still behaves
/// exactly as the pristine source with only its own replacement applied.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class NestedSchemataTests
{
    private const string Source = """
        namespace Probe;

        public static class Chain
        {
            public static bool InRanges(int c) =>
                c >= 10 && c <= 19 || c >= 30 && c <= 39 || c >= 50 && c <= 59 || c >= 70 && c <= 79
                || c >= 90 && c <= 99 || c >= 110 && c <= 119;

            public static int Sum(int a, int b) => a + b - a * b + (a - b) * 2 - b;

            public static bool Not(int a, int b) => !(a > b || a == 3 && b < 5);

            // Pattern schemata in an expression arm (`&&`), expression schemata in a pattern's
            // operand and in switch arm values.
            public static bool InBand(int a, int b) => a + b is > 0 and < 10 && b != 2;

            public static int Grade(int a, int b) =>
                (a - b) switch
                {
                    > 0 and < 10 => a * 2 + b,
                    <= 0 => a - b * 3,
                    _ => a + b,
                };

            // A closure built in one mutant's arm (`&&` -> `||`) and called under another.
            private static System.Func<int, bool> _kept;

            public static bool Keep(int n) => (_kept = x => x > 0 && x < n) != null && n > 3;

            public static bool Run(int x) => _kept(x);
        }
        """;

    private static readonly (string Method, object[] Args)[] Grid =
    [
        .. new[] { 0, 9, 10, 11, 19, 20, 30, 39, 40, 55, 70, 79, 90, 99, 110, 119, 120 }
            .Select(c => ("InRanges", new object[] { c })),
        .. new[] { (0, 0), (1, 2), (3, 1), (2, 5), (-1, 4) }.Select(p => ("Sum", new object[] { p.Item1, p.Item2 })),
        .. new[] { (3, 4), (3, 6), (5, 1), (0, 0), (2, 9) }.Select(p => ("Not", new object[] { p.Item1, p.Item2 })),
        .. new[] { 2, 3, 4, 5 }.Select(n => ("Keep", new object[] { n })),
        .. new[] { (0, 0), (0, 1), (1, 2), (2, 2), (5, 4), (9, 0), (10, 0), (3, 7), (12, 1), (-3, 3) }
            .SelectMany(p => new[] { ("InBand", new object[] { p.Item1, p.Item2 }), ("Grade", [p.Item1, p.Item2]) }),
    ];

    private static Rewritten Weave(bool strip)
    {
        SchemataRewriter.StripNestedSchemata = strip;
        try
        {
            return Snippets.Rewrite(Source);
        }
        finally
        {
            SchemataRewriter.StripNestedSchemata = true;
        }
    }

    // A value, or the exception a mutant throws (`a / b` at b == 0): either must match.
    private static string Outcome(System.Reflection.Assembly asm, string method, object[] args)
    {
        try
        {
            return $"{Snippets.Call(asm, "Probe.Chain", method, args)}";
        }
        catch (System.Reflection.TargetInvocationException e)
        {
            return e.InnerException!.GetType().Name;
        }
    }

    private static int ActiveCalls(Rewritten r) =>
        r
            .Mutated
            .SyntaxTrees
            .First(t => t.FilePath.EndsWith("Snippet.cs"))
            .ToString()
            .Split("MutantContext.IsActive(")
            .Length - 1;

    [Test]
    public async Task A_chain_of_mutated_operators_weaves_to_polynomial_size()
    {
        var copied = Weave(strip: false);
        var stripped = Weave(strip: true);
        await Snippets.AssertMutatedCompiles(stripped);
        await Assert.That(stripped.Catalog.Count).IsEqualTo(copied.Catalog.Count);
        // Copying: every arm repeated its operands' schemata, 2^11 copies of the first range's.
        await Assert.That(ActiveCalls(stripped) * 10).IsLessThan(ActiveCalls(copied));
        await Assert.That(ActiveCalls(stripped)).IsLessThan(stripped.Catalog.Count * 4)
            .Because(
                $"{stripped.Catalog.Count} mutants, {ActiveCalls(stripped)} IsActive calls (copying: {ActiveCalls(copied)})");
    }

    [Test]
    public async Task Every_mutant_behaves_as_it_did_when_arms_copied_their_operands()
    {
        var copied = Weave(strip: false);
        var stripped = Weave(strip: true);
        var before = copied.LoadMutated();
        var after = stripped.LoadMutated();
        var pristine = stripped.LoadPristine();
        foreach (var (method, args) in Grid)
        {
            await Assert.That(Outcome(after, method, args)).IsEqualTo(Outcome(pristine, method, args));
        }

        foreach (var m in stripped.Catalog)
        {
            var twin = copied.Catalog.Single(c => c.Id == m.Id);
            await Assert.That((twin.Symbol, twin.StartLine, twin.StartColumn)).IsEqualTo(
                (m.Symbol, m.StartLine, m.StartColumn));
            foreach (var (method, args) in Grid)
            {
                var want = Activation.With(m.Id, () => Outcome(before, method, args));
                var got = Activation.With(m.Id, () => Outcome(after, method, args));
                await Assert.That(got).IsEqualTo(want)
                    .Because($"#{m.Id} {m.Category} `{m.Symbol}` at {method}({string.Join(", ", args)})");
            }
        }
    }

    // A lambda in an arm can outlive the arm's activation: built while one mutant is active,
    // kept, and called while another is. Its body keeps live selection, as it did when arms
    // copied their operands, so the later mutant still applies inside it.
    [Test]
    public async Task A_closure_built_in_one_arm_keeps_live_selection_under_another()
    {
        var copied = Weave(strip: false);
        var stripped = Weave(strip: true);
        var before = copied.LoadMutated();
        var after = stripped.LoadMutated();
        var site = stripped.In("Keep").ToList();
        await Assert.That(site.Count).IsGreaterThan(4).Because(stripped.Dump());

        string Later(System.Reflection.Assembly asm, int built, int called, int x)
        {
            Activation.With(built, () => Outcome(asm, "Keep", [5]));
            return Activation.With(called, () => Outcome(asm, "Run", [x]));
        }

        foreach (var built in site)
        {
            foreach (var called in site)
            {
                foreach (var x in new[] { 0, 1, 4, 5 })
                {
                    await Assert.That(Later(after, built.Id, called.Id, x))
                        .IsEqualTo(Later(before, built.Id, called.Id, x))
                        .Because(
                            $"built under #{built.Id} `{built.Symbol}`, called under #{called.Id} `{called.Symbol}`, x = {x}");
                }
            }
        }
    }
}
