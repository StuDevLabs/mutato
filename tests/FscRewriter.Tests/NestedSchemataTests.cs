namespace FscRewriter.Tests;

/// <summary>
/// #853: a nested site's schemata must not be copied into its parent's mutated arms.
///
/// <para>SageTUI's <c>Buffer.fs</c> carries one <c>||</c> chain of ~50 comparisons (a Unicode
/// width table). Each <c>||</c> is a site whose slice is the whole chain to its left, so the
/// sites nest ~50 deep. Copying every child's schema into every arm of its parent made the
/// rendered text grow by a factor of (arms + 1) per level: fsc-mutato ran out of memory
/// building the string, failed open to the original sources, and left no catalog, which the
/// CLI then misreported as a compile skipped as up to date.</para>
///
/// <para>Those copies were dead code. Only one mutant is active at a time, so inside a parent's
/// arm every child is dormant and takes its <c>else</c> branch, the original text; and coverage
/// is recorded only in the baseline pass, when no arm is taken at all. A child's schema keeps
/// the one place it can run: the parent's <c>else</c> arm. Deferred code is the exception, as
/// in csc-mutato: a closure an arm builds can outlive the arm.</para>
/// </summary>
public class NestedSchemataTests
{
    /// <summary>A left-nested <c>||</c> chain of <paramref name="operands"/> comparisons, the
    /// shape of SageTUI's <c>RuneWidth.getColumnWidth</c> guard.</summary>
    private static string Chain(int operands) => $$"""
        namespace Probe

        module Width =
            let wide (v: int) =
                {{string.Join(" ||\n            ", Enumerable.Range(1, operands).Select(k => $"v = {k * 3}"))}}
        """;

    [Test]
    public async Task A_parents_arms_carry_no_copy_of_its_childrens_schemata()
    {
        // Eight operands: seven `||` sites nested seven deep, each with its own arms, and eight
        // `=` leaves. With the children copied into every arm this renders megabytes; without,
        // each level costs its arms times its slice, which is quadratic in the depth at worst.
        var source = Chain(8);
        var r = Snippets.Collect(source);
        var rendered = r.RenderedSnippet();

        await Assert.That(r.Catalog.Count).IsGreaterThan(15).Because(r.Dump());
        await Assert.That(rendered.Length).IsLessThan(32 * 1024).Because(
            $"{rendered.Length:N0} chars rendered from {source.Length:N0}: nested schemata multiply per level\n{r.Dump()}");

        // Every id still has its own arm, once: the children's live in their parent's else arm.
        foreach (var m in r.Catalog)
        {
            var arms = rendered.Split($"Mutato.MutantContext.IsActive {m.Id} then").Length - 1;
            await Assert.That(arms).IsEqualTo(1).Because($"mutant #{m.Id} `{m.Symbol}`\n{rendered}");
        }
    }

    [Test]
    public async Task A_fifty_operand_chain_instruments_every_arm_and_each_one_is_live()
    {
        // SageTUI's depth. Before #853 this ran fsc-mutato out of memory.
        const int operands = 50;
        var r = Snippets.Rewrite(Chain(operands));
        var rec = r.Recovery ?? throw new InvalidOperationException(r.Dump());

        await Assert.That(rec.Outcome).IsEqualTo("ok").Because(r.Dump());
        await Assert.That(rec.Kept).IsEqualTo(rec.Collected).Because(r.Dump());
        await Assert.That(r.Catalog.Count).IsEqualTo(rec.Kept).Because(r.Dump());

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();
        // Every listed value and its neighbours on both sides, plus the ends.
        var grid = Enumerable.Range(-1, operands * 3 + 3).ToArray();

        object? Wide(System.Reflection.Assembly asm, int v) => Snippets.Call(asm, "Probe.Width", "wide", [v]);

        foreach (var v in grid)
        {
            await Assert.That(Wide(mutated, v)).IsEqualTo(Wide(pristine, v)).Because($"baseline divergence at {v}");
        }

        foreach (var m in r.Catalog)
        {
            using var _ = new Activation(m.Id);
            var flipped = grid.Any(v => !Equals(Wide(mutated, v), Wide(pristine, v)));
            await Assert.That(flipped).IsTrue().Because(
                $"mutant #{m.Id} (`{m.Symbol}` at {m.StartLine},{m.StartColumn}) never diverged:\n{r.Dump()}");
        }
    }

    [Test]
    // The lambda as the `+` site's own child, and below an eager site of its own (the `- 0`),
    // which a parent's arm copies as plain text everywhere but inside the lambda.
    [Arguments("k + keep (fun (x: int) -> x * 2)")]
    [Arguments("k + (keep (fun (x: int) -> x * 2) - 0)")]
    public async Task A_closure_built_in_a_parents_arm_keeps_its_childrens_schemata(string make)
    {
        // The exception csc-mutato's Deschema makes too: a closure built while the parent's
        // mutant is active can be kept and called after it, under another mutant. `make` saves
        // one from inside the `+` site's slice; called under the `*` mutant later, the copy the
        // `-` arm built must still run that mutant.
        var r = Snippets.Rewrite($$"""
            namespace Probe

            module Deferred =
                let mutable saved: int -> int = id

                let keep (f: int -> int) =
                    saved <- f
                    0

                let make (k: int) = {{make}}
                let callSaved (x: int) = saved x
            """);
        var plus = r.Catalog.Single(m => m.Op == "+");
        var times = r.Catalog.Where(m => m.Op == "*").ToList();
        await Assert.That(times).IsNotEmpty().Because(r.Dump());

        var mutated = r.LoadMutated();
        using (new Activation(plus.Id))
        {
            await Assert.That(Snippets.Call(mutated, "Probe.Deferred", "make", [1])).IsEqualTo(1).Because(r.Dump());
        }

        foreach (var m in times)
        {
            using var _ = new Activation(m.Id);
            await Assert.That(Snippets.Call(mutated, "Probe.Deferred", "callSaved", [6])).IsNotEqualTo(12).Because(
                $"mutant #{m.Id} `{m.Symbol}` is dead in the closure the `+` arm built:\n{r.Dump()}");
        }
    }
}
