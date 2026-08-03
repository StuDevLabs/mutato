namespace FscRewriter.Tests;

/// <summary>
/// Corpus tests for the rewrite decisions themselves: which sites become candidates,
/// how they are attributed (DeclaringType/MethodName — what the catalog, the --filter
/// and the report key on), which are deliberately carved out, and what the backstop
/// drops. Every snippet's mutated output is emitted by the real fsc, so "the catalog
/// says X" always implies "and it compiles".
/// </summary>
public class RewriteTests
{
    [Test]
    public async Task Tranche1_operator_families_are_all_covered()
    {
        var r = Snippets.Rewrite("""
            namespace Probe

            module Ops =
                let arith (a: int) (b: int) = (a + b) - (a * b) / 1 + (a % 2)
                let compare (a: int) (b: int) = (a < b, a <= b, a > b, a >= b, a = b, a <> b)
                let logic (a: bool) (b: bool) = (a && b) || (a && not b)
            """);
        var pairs = r.Catalog.Select(m => (m.Op, m.To)).ToHashSet();
        (string, string)[] expected =
            [("+", "-"), ("-", "+"), ("*", "/"), ("/", "*"), ("%", "*"),
             ("<", ">="), ("<=", ">"), (">", "<="), (">=", "<"), ("=", "<>"), ("<>", "="),
             ("&&", "||"), ("||", "&&")];
        foreach (var e in expected)
        {
            await Assert.That(pairs.Contains(e)).IsTrue().Because($"missing {e}:\n{r.Dump()}");
        }

        var categories = r.Catalog.Select(m => m.Category).ToHashSet();
        foreach (var c in (string[])["Arithmetic", "Comparison", "Equality", "Logical"])
        {
            await Assert.That(categories.Contains(c)).IsTrue().Because(r.Dump());
        }
    }

    [Test]
    public async Task Catalog_attribution_names_the_declaring_scope_and_binding()
    {
        var r = Snippets.Rewrite("""
            namespace Probe

            module Outer =
                let topAdd (a: int) (b: int) = a + b

                module Inner =
                    let nested (x: int) = x * 2

            type Machine(seed: int) =
                member _.Step (n: int) = seed + n
            """);
        var top = r.Catalog.Single(m => m.MethodName == "topAdd");
        await Assert.That(top.DeclaringType).IsEqualTo("Probe.Outer").Because(r.Dump());
        var nested = r.Catalog.Single(m => m.MethodName == "nested");
        await Assert.That(nested.DeclaringType).IsEqualTo("Probe.Outer.Inner").Because(r.Dump());
        var member_ = r.Catalog.Single(m => m.MethodName == "Step");
        await Assert.That(member_.DeclaringType).IsEqualTo("Probe.Machine").Because(r.Dump());
    }

    [Test]
    public async Task Type_filter_scopes_the_rewrite()
    {
        const string Source = """
            namespace Probe

            module Keep =
                let f (a: int) (b: int) = a + b

            module Drop =
                let g (a: int) (b: int) = a - b
            """;
        var r = Snippets.Rewrite(Source, typeFilter: "Probe.Keep");
        await Assert.That(r.Catalog.Count).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog[0].DeclaringType).IsEqualTo("Probe.Keep").Because(r.Dump());
    }

    [Test]
    public async Task Inline_bodies_are_carved_out()
    {
        // Inline bodies are compiled into CONSUMER assemblies, where the internal
        // injected runtime is unreachable — mutating them would break downstream
        // compiles (the FsToolkit finding: 390 inline fns, carve-out is load-bearing).
        var r = Snippets.Rewrite("""
            namespace Probe

            module Inl =
                let inline addInline a b = a + b
                let addPlain (a: int) (b: int) = a + b
            """);
        await Assert.That(r.Catalog.Count).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog[0].MethodName).IsEqualTo("addPlain").Because(r.Dump());
    }

    [Test]
    public async Task Quotation_bodies_are_carved_out()
    {
        // Quotation consumers analyze the captured tree; a schemata inside one changes
        // observed structure even when dormant — the F# analogue of C# expression trees.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Q =
                let quoted () = <@ 1 + 2 @>
                let plain (a: int) (b: int) = a + b
            """);
        await Assert.That(r.Catalog.Count).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog[0].MethodName).IsEqualTo("plain").Because(r.Dump());
    }

    [Test]
    public async Task Literal_bindings_are_carved_out()
    {
        // [<Literal>] initializers must stay compile-time constants; a schemata there is
        // a guaranteed compile error, so the walker skips rather than leaning on the
        // backstop.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Lit =
                [<Literal>]
                let Answer = 40 + 2
                let plain (a: int) (b: int) = a + b
            """);
        await Assert.That(r.Catalog.Count).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog[0].MethodName).IsEqualTo("plain").Because(r.Dump());
    }

    [Test]
    public async Task String_concat_plus_is_screened_syntactically()
    {
        var r = Snippets.Rewrite("""
            namespace Probe

            module S =
                let greet (name: string) = "hi " + name
                let count (a: int) (b: int) = a + b
            """);
        await Assert.That(r.Catalog.Count).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog[0].MethodName).IsEqualTo("count").Because(r.Dump());
    }

    [Test]
    public async Task Backstop_drops_only_the_uncompilable_mutant()
    {
        // `+` on a custom type with no `-` defined: the swap is a type error the
        // syntactic screens can't see. The backstop must drop exactly that mutant —
        // the int-typed `+` inside the operator's own body stays and compiles.
        var r = Snippets.Rewrite("""
            namespace Probe

            type V =
                | V of int

                static member (+) (V a, V b) = V (a + b)

            module VOps =
                let combine (a: V) (b: V) = a + b
            """);
        await Assert.That(r.Log.Any(l => l.Contains("backstop dropped"))).IsTrue().Because(
            $"expected a backstop drop for combine's `+` on V:\n{r.Dump()}");
        await Assert.That(r.Catalog.Count).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog[0].DeclaringType).IsEqualTo("Probe.V").Because(
            $"the survivor must be the int `+` inside the (+) member, not combine's:\n{r.Dump()}");
    }

    [Test]
    public async Task Lambda_bodies_yield_one_candidate_per_site()
    {
        // Regression, Giraffe 2026-08-03: SynExpr.Lambda keeps `parsedData` (the
        // pre-desugaring copy of args + body) beside the desugared body, so a generic
        // field walk collected every in-lambda expression TWICE. The duplicate shares the
        // original's span, nests as its child, and the outer copy then renders unmutated
        // source — a catalogued mutant nothing can kill. 8 of Giraffe's 79 sites, all
        // inside lambdas, and each phantom landed in the survivor column.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Lam =
                let bumped (xs: int list) = xs |> List.map (fun x -> x + 1)
                let picked (xs: int list) = xs |> List.filter (fun x -> x > 0 && x < 10)
                let curried = fun (a: int) (b: int) -> a + b * 2
                let destructured = fun (a: int, b: int) -> a - b
            """);

        var spans = r.Catalog.Select(m => (m.StartLine, m.StartColumn, m.Symbol)).ToList();
        await Assert.That(spans.Distinct().Count()).IsEqualTo(spans.Count).Because(
            $"a span produced two identical candidates — the outer one is an unkillable phantom:\n{r.Dump()}");
        // +, >, &&, <, +, *, -  — one each, none of them doubled.
        await Assert.That(r.Catalog.Count).IsEqualTo(7).Because(r.Dump());
    }

    [Test]
    public async Task Multi_line_slice_with_unsafe_tokens_is_screened_not_broken()
    {
        // A multi-line operand carrying a comment cannot be collapsed onto one line
        // (the comment would swallow the rest). The candidate must be dropped by the
        // collapse screen — and everything else still compiles and mutates.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Screen =
                let guarded (a: int) (b: int) =
                    (a > 0
                     // boundary note
                     && b > 0)
                let plain (a: int) (b: int) = a + b
            """);
        await Assert.That(r.Catalog.Any(m => m.Op == "&&")).IsFalse().Because(
            $"the commented multi-line && must be screened out:\n{r.Dump()}");
        await Assert.That(r.Catalog.Any(m => m.Op == "+")).IsTrue().Because(r.Dump());
    }
}
