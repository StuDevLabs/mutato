namespace RewriteCore.Tests;

/// <summary>
/// The schemata wiring itself, verified per mutant (the F# twin of the C# harness's
/// ActivationTests): every catalogued mutant must be (a) inert when no mutant is
/// active — the mutated assembly is observationally identical to pristine — and
/// (b) LIVE when selected: activating its id changes the observable result somewhere
/// on a boundary-covering input grid. Inert-at-baseline is the dangling-else incident
/// class at unit scale; catalogued-but-dead would be a phantom survivor in reports.
/// </summary>
[NotInParallel(Snippets.NotInParallelGroup)]
public class ActivationTests
{
    private const string Calc = """
        namespace Probe

        module Calc =
            let add (a: int) (b: int) = a + b
            let big (x: int) = x > 10
            let both (a: bool) (b: bool) = a && b
            let divides (a: int) (b: int) = a % b = 0
            let mix (a: int) (b: int) (c: int) = a + b * c
        """;

    // Boundary-covering probe grid: every operator family has at least one grid point
    // where each of its mutants diverges (`>` -> `<=` flips everywhere but boundary
    // coverage keeps it honest; `%` -> `*` diverges at (4, 2); nested `+`/`*` in mix
    // diverge at (1, 2, 3) under either mutation).
    private static List<(string Method, object?[] Args)> Grid() =>
    [
        ("add", [1, 2]), ("add", [0, 0]), ("add", [-1, 3]), ("add", [2, 2]),
        ("big", [9]), ("big", [10]), ("big", [11]),
        ("both", [true, true]), ("both", [true, false]), ("both", [false, true]), ("both", [false, false]),
        ("divides", [4, 2]), ("divides", [5, 2]), ("divides", [3, 3]),
        ("mix", [1, 2, 3]), ("mix", [2, 3, 1]), ("mix", [0, 5, 2]),
    ];

    [Test]
    public async Task Every_injected_mutant_is_inert_at_baseline_and_live_when_selected()
    {
        var r = Snippets.Rewrite(Calc);
        await Assert.That(r.Catalog.Count).IsGreaterThanOrEqualTo(6).Because(
            $"expected +, >, &&, %, =, and mix's +/* candidates:\n{r.Dump()}");

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        object? Probe(System.Reflection.Assembly asm, (string Method, object?[] Args) p) =>
            Snippets.Call(asm, "Probe.Calc", p.Method, p.Args);

        // (a) Baseline parity, point by point.
        foreach (var p in Grid())
        {
            await Assert.That(Probe(mutated, p)).IsEqualTo(Probe(pristine, p)).Because(
                $"baseline divergence at {p.Method}({string.Join(", ", p.Args)}) — instrumentation changed inactive behaviour");
        }

        // (b) Every mutant is live: selecting its id flips at least one grid point.
        foreach (var m in r.Catalog)
        {
            var active = r.LoadMutated(m.Id);
            var flipped = Grid().Any(p => !Equals(Probe(active, p), Probe(pristine, p)));
            await Assert.That(flipped).IsTrue().Because(
                $"mutant #{m.Id} (`{m.Op}` -> `{m.To}` at {m.Line},{m.Col}) never diverged — catalogued but dead:\n{r.Dump()}");
        }
    }

    [Test]
    public async Task Multi_line_condition_mutant_is_live_after_collapse()
    {
        // The FsToolkit regression shape: a while condition whose second line sits LEFT
        // of where the schemata `if` lands. Splicing without collapsing breaks the parse
        // (FS3122); the fix collapses branch copies onto one line — and the mutant must
        // then be genuinely selectable, not just compilable.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Loop =
                let scanSteps (xs: int[]) =
                    let mutable found = -1
                    let mutable i = 0
                    let mutable steps = 0
                    while found < 0
                          && i < xs.Length do
                        steps <- steps + 1
                        if xs[i] < 0 then found <- i
                        i <- i + 1
                    steps
            """);
        var andMutant = r.Catalog.FirstOrDefault(m => m.Op == "&&");
        await Assert.That(andMutant).IsNotNull().Because($"multi-line && candidate was screened out:\n{r.Dump()}");

        var pristine = r.LoadPristine();
        int[] input = [3, -7, 4];
        object? Steps(System.Reflection.Assembly asm) => Snippets.Call(asm, "Probe.Loop", "scanSteps", [input]);

        // Dormant: parity (pristine stops after the hit at index 1 — 2 iterations).
        await Assert.That(Steps(r.LoadMutated())).IsEqualTo(Steps(pristine));
        // `&&` -> `||`: the early-exit condition no longer stops the loop, so it walks
        // the whole array — 3 iterations instead of 2.
        await Assert.That(Steps(r.LoadMutated(andMutant!.Id))).IsNotEqualTo(Steps(pristine))
            .Because($"&& mutant #{andMutant!.Id} did not diverge:\n{r.Dump()}");
    }
}
