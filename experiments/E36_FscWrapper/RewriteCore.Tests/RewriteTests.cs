namespace RewriteCore.Tests;

/// <summary>
/// Corpus tests for the rewrite decisions themselves: which sites become candidates,
/// which are deliberately carved out, and what the backstop drops. Every snippet's
/// mutated output is emitted by the real fsc, so "the catalog says X" always implies
/// "and it compiles".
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
        await Assert.That(r.Catalog[0].Line).IsEqualTo(5).Because($"the surviving mutant must be addPlain's:\n{r.Dump()}");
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
        await Assert.That(r.Catalog[0].Line).IsEqualTo(5).Because($"the surviving mutant must be plain's:\n{r.Dump()}");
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
        await Assert.That(r.Catalog[0].Line).IsEqualTo(6).Because($"the surviving mutant must be plain's:\n{r.Dump()}");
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
        await Assert.That(r.Catalog[0].Line).IsEqualTo(5).Because($"the surviving mutant must be count's:\n{r.Dump()}");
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
        await Assert.That(r.Catalog[0].Line).IsEqualTo(6).Because(
            $"the survivor must be the int `+` inside the (+) member, not combine's:\n{r.Dump()}");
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
