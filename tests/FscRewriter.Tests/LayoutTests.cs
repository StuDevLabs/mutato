namespace FscRewriter.Tests;

/// <summary>
/// M3's acceptance surface: the shapes the pre-M3 collapse screen rejected wholesale.
/// A multi-line branch copy is now re-indented rather than folded onto one line, so a
/// lambda body, a match arm, a `|&gt;` chain, a list literal and an interior comment — line
/// or block — can all sit inside a mutated span. Each shape must clear three bars at
/// once — CATALOGUED
/// (the site survived the screen), COMPILING (the real fsc emitted the mutated assembly,
/// which <see cref="Snippets.Rewrite"/> enforces by throwing otherwise) and LIVE (the
/// mutant is inert at baseline and observably diverges when selected). Two of those bars
/// are cheap to fake: a screen that drops everything is trivially "compiling", and a
/// splice that mangles layout without breaking the parse is trivially "catalogued".
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class LayoutTests
{
    // Every function wraps a MULTI-LINE operand in an operator application, so the outer
    // site's span straddles lines and its copy is the thing being re-indented. The inner
    // single-line sites ride along as nested schemata — which is what proves the delta
    // survives a child schema growing the line under it.
    private const string Shapes = """
        namespace Probe

        module Layout =
            let lambdaBody (xs: int[]) =
                (xs |> Array.sumBy (fun x ->
                    let doubled = x * 2
                    doubled + 1)) + 100

            let matchArm (n: int) =
                (match n with
                 | 0 -> 10
                 | v when v > 5 -> v * 2
                 | v -> v + 1) - 3

            let pipeline (xs: int[]) =
                (xs
                 |> Array.filter (fun x -> x % 2 = 0)
                 |> Array.length) > 1

            let listLiteral (n: int) =
                (List.sum [ n + 1
                            n * 2
                            n - 3 ]) + n

            let commented (a: int) (b: int) =
                (a > 0
                 // boundary note
                 && b > 0)

            let blockCommented (a: int) (b: int) =
                (a > 0
                 (* a block comment
                    spanning lines *)
                 && b > 0)
        """;

    // Boundary-covering, worked per shape: matchArm needs 5 AND 6 to separate the three
    // relational arms of `v > 5` from each other; pipeline needs both a 2-even and a
    // 1-even list, since `=` -> `<>` selects the odds and only an odd/even count
    // imbalance shows it; commented needs (0,1) and (1,0) for the two boundary shifts.
    private static List<(string Method, object?[] Args)> Grid() =>
    [
        ("lambdaBody", [new[] { 1, 2, 3 }]),
        ("matchArm", [0]), ("matchArm", [5]), ("matchArm", [6]),
        ("pipeline", [new[] { 1, 2, 3, 4 }]), ("pipeline", [new[] { 1, 2, 3 }]),
        ("listLiteral", [4]),
        ("commented", [1, 1]), ("commented", [0, 1]), ("commented", [1, 0]),
        ("blockCommented", [1, 1]), ("blockCommented", [0, 1]), ("blockCommented", [1, 0]),
    ];

    [Test]
    public async Task Multi_line_shapes_are_catalogued_live_and_lose_nothing_to_the_gates()
    {
        var r = Snippets.Rewrite(Shapes);

        // Sites: 3 in lambdaBody, 4 in matchArm, 4 in pipeline (its `xs |> Array.filter …`
        // stage removal is tranche 2's row 11), 4 in listLiteral, 3 in each comment shape —
        // 21. Mutants: 33, because the six relational sites each carry the {shift, negation}
        // pair (M2, narrowed by #198), the other fifteen carry one replacement, matchArm's
        // `when v > 5` carries the guard pair (row 9) and each comment shape's `&&` carries
        // its two operand forcings (row 5).
        //
        // `listLiteral` contributes NO row-14 mutant, and that is the multi-line half of
        // the comprehension screen: `[ n + 1 \n n * 2 \n n - 3 ]` is a Sequential whose
        // parts are elements, not statements.
        await Assert.That(r.Catalog.Count).IsEqualTo(33).Because(r.Dump());
        await Assert.That(r.Catalog.Any(m => m.Category == "BlockRemoval")).IsFalse().Because(r.Dump());

        // Every shape contributes at least one site whose span straddles lines — the
        // whole point. Without this the suite would still pass on a screen that quietly
        // kept only the single-line inner sites.
        foreach (var method in (string[])["lambdaBody", "matchArm", "pipeline", "listLiteral", "commented", "blockCommented"])
        {
            await Assert.That(r.Catalog.Any(m => m.MethodName == method && m.StartLine != m.EndLine))
                .IsTrue().Because($"{method} produced no multi-line site:\n{r.Dump()}");
        }

        // Re-indent is meant to be free where collapse was not: nothing may reach the
        // parse gate or the fsc backstop. A drop here is a layout bug wearing a
        // "conservative" hat.
        await Assert.That(r.Log.Any(Snippets.IsGateDrop))
            .IsFalse().Because($"a gate ate a mutant these shapes should keep:\n{r.Dump()}");

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();
        object? Probe(System.Reflection.Assembly asm, (string Method, object?[] Args) p) =>
            Snippets.Call(asm, "Probe.Layout", p.Method, p.Args);

        // Inert at baseline. Re-indentation lands inside the DORMANT `else` arm too, so
        // this is the assertion that would catch a shift landing inside a string literal
        // — a value change no compile error and no parse gate can see.
        foreach (var p in Grid())
        {
            await Assert.That(Probe(mutated, p)).IsEqualTo(Probe(pristine, p)).Because(
                $"baseline divergence at {p.Method}({string.Join(", ", p.Args)}) — instrumentation changed inactive behaviour:\n{r.Dump()}");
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
