namespace FscRewriter.Tests;

/// <summary>
/// #229 — the F# spelling of the dangling-else statement-schema defect the C# front-end hit
/// on Brighter. A schema arm is spelled <c>if MUTATO(id) then &lt;arm&gt; elif … else &lt;original&gt;</c>;
/// when an arm's own text ends in a construct that swallows what follows it — a bare
/// <c>if … then … else …</c>, a <c>match</c>, a <c>fun</c> — the schema's own <c>elif</c>/<c>else</c>
/// binds to the arm instead of to the schema, and the file fails the PARSE gate. The gate
/// has no narrowing below the file, so one such site costs every mutant in the file:
/// Fantomas.Core's <c>CodePrinter.fs</c> is 4,121 lines and ~615 candidates, reverted whole on
/// <c>let totalNewlines = n + if addNewline then 1 else 0</c>.
///
/// Giraffe holds ZERO of these shapes, which is why three tranches shipped without seeing it,
/// so these fixtures are the whole standing cover.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class DanglingElseTests
{
    // Every function's mutable site ENDS in a construct that runs to the end of the line and
    // keeps going: whatever token follows is read as part of it. `dangleIf` is #229's own
    // six-line repro, reduced from CodePrinter.fs:113.
    //
    // `twoArms` earns its place separately: a relational site carries {shift, negation}
    // (M2, narrowed by #198), so its first arm is followed by ` elif ` rather than by
    // ` else ` — a different token, the same swallow.
    private const string Shapes = """
        namespace Probe

        module Dangle =
            let dangleIf (n: int) (addNewline: bool) =
                let total = n + if addNewline then 1 else 0
                total

            let dangleMultiLine (n: int) (addNewline: bool) =
                n
                + if addNewline then 1
                  else 0

            let dangleMatch (n: int) (kind: int) =
                n * match kind with
                    | 0 -> 2
                    | _ -> 3

            let twoArms (a: int) (b: int) =
                (if a < b then 1 else 0) + 10
        """;

    private static List<(string Method, object?[] Args)> Grid() =>
    [
        ("dangleIf", [7, true]), ("dangleIf", [7, false]),
        ("dangleMultiLine", [7, true]), ("dangleMultiLine", [7, false]),
        ("dangleMatch", [7, 0]), ("dangleMatch", [7, 1]),
        // The relational pair needs a = b to separate the shift from the negation.
        ("twoArms", [1, 2]), ("twoArms", [2, 2]), ("twoArms", [3, 2]),
    ];

    [Test]
    public async Task Arms_ending_in_a_swallowing_construct_survive_the_parse_gate()
    {
        var r = Snippets.Rewrite(Shapes);

        // The bar that matters: nothing reaches the parse gate. A whole-file revert here
        // reads as "0 mutants" downstream, which is indistinguishable from a file with
        // nothing to mutate (#238) — so the count assertion below is the second line of
        // defence, not the first.
        await Assert.That(r.Log.Any(Snippets.IsGateDrop))
            .IsFalse().Because($"a gate ate the file:\n{r.Dump()}");

        // Keyed on the binding `MethodName` reports, which is the INNERMOST one — `dangleIf`'s
        // site sits inside its `let total = …`, so that is the name that lands in the catalog.
        foreach (var binding in (string[])["total", "dangleMultiLine", "dangleMatch", "twoArms"])
        {
            await Assert.That(r.Catalog.Any(m => m.MethodName == binding))
                .IsTrue().Because($"{binding} produced no mutant at all:\n{r.Dump()}");
        }

        // Six sites, one replacement each but for the relational pair — a count assertion so a
        // future screen cannot buy "no gate drops" by declining to collect these shapes at all.
        await Assert.That(r.Catalog.Count).IsEqualTo(6).Because(r.Dump());

        // Inert at baseline — the parens are inside the dormant `else` arm too, so this is
        // what would catch a wrap that changed the original's meaning rather than just its
        // parse.
        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        object? Probe(System.Reflection.Assembly asm, (string Method, object?[] Args) p) =>
            Snippets.Call(asm, "Probe.Dangle", p.Method, p.Args);

        foreach (var p in Grid())
        {
            await Assert.That(Probe(mutated, p)).IsEqualTo(Probe(pristine, p)).Because(
                $"baseline divergence at {p.Method}({string.Join(", ", p.Args)}):\n{r.Dump()}");
        }

        foreach (var m in r.Catalog)
        {
            using var _ = new Activation(m.Id);
            var flipped = Grid().Any(p => !Equals(Probe(mutated, p), Probe(pristine, p)));
            await Assert.That(flipped).IsTrue().Because(
                $"mutant #{m.Id} (`{m.Symbol}` in {m.MethodName} at {m.StartLine},{m.StartColumn}) never diverged — phantom:\n{r.Dump()}");
        }
    }
}
