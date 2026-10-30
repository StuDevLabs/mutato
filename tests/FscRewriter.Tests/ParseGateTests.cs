namespace FscRewriter.Tests;

/// <summary>
/// #236's acceptance surface: the parse gate NARROWS instead of discarding.
///
/// <para>Every shape here breaks the parse the way the corpus does — the offside rule —
/// by the simpler of its two routes in. A splice widens the line it sits on; when that
/// line carries a construct which continues below, the continuation is suddenly to the
/// LEFT of a context that just moved right, and fsc refuses it. Nothing about the M3
/// re-indent is involved, which is what makes it constructible in six lines. The other
/// route is the re-indent itself, and it is what `CodePrinter.fs`' one guilty arm rides
/// (#263) — reproducing that needs the defect it is filed against, so it stays there.</para>
///
/// <para>Both routes are why the multi-line cut is a PRIOR and not a verdict. It is a
/// good prior — the corpus's only live culprit is in fact multi-line — and it was still
/// paying 24 innocent arms to catch one guilty one.</para>
///
/// <para>Each fixture asserts on the SET the gate keeps, not just its size: the guilty
/// arms go, every innocent arm stays catalogued, compiles (<see cref="Snippets.Rewrite"/>
/// throws otherwise), stays inert at baseline, and diverges when selected. A narrowing
/// that kept a phantom would pass the first three bars and fail the last.</para>
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class ParseGateTests
{
    // The guilty arms are MULTI-LINE — `(xs |> List.length) > 0` straddles two lines, and
    // its second line carries `then match n with` over arms aligned below. The innocent
    // arms include a multi-line site of their own, which is what the old fixed pivot ate:
    // 6 mutants before, 7 now.
    private const string GuiltyMultiLine = """
        namespace Probe

        module P =
            let innocent (a: int) (b: int) =
                (a > 0
                 && b > 0)

            let guilty (xs: int[]) (n: int) =
                if (xs
                    |> Array.length) > 0 then match n with
                                              | 0 -> 1
                                              | _ -> 2
                else 3
        """;

    // Two independent culprits, one on each side of the pivot: the multi-line `&&` site
    // and the single-line `b` operand forcing that shares its closing line. Neither half
    // is clean alone, so the bisect has to recurse into BOTH — the old gate cut the
    // multi-line half, re-parsed, still failed, and reverted the file: 0 mutants before,
    // 10 now.
    private const string TwoCulprits = """
        namespace Probe

        module P =
            let innocent (a: int) (b: int) =
                (a > 0
                 && b > 0)

            let guilty (a: int) (b: bool) (n: int) =
                if (a > 0
                    && b) then match n with
                               | 0 -> 1
                               | _ -> 2
                else 3
        """;

    // The guilty arms are SINGLE-LINE (`n > 0` on the `if` line), so the multi-line pivot
    // is clean and the bisect must recurse the other way. This is the shape the old gate
    // was worst at: it dropped the innocent multi-line arm, re-parsed, still failed, and
    // reverted the file — 0 mutants before, 7 now.
    private const string GuiltySingleLine = """
        namespace Probe

        module P =
            let g (a: int) (b: int) (n: int) =
                let ok = (a > 0
                          && b > 0)
                if n > 0 then match n with
                              | 0 -> 1
                              | _ -> 2
                else (if ok then 4 else 3)
        """;

    [Test]
    public async Task Guilty_multi_line_arms_go_and_the_innocent_multi_line_site_stays()
    {
        var r = await Narrowed(GuiltyMultiLine, kept: 7, dropped: 2);

        // Everything kept is in `innocent`; the guilty site (line 9-10) contributed
        // nothing else, so its whole two-arm Comparison pair is the drop.
        await Assert.That(r.Catalog.All(m => m.MethodName == "innocent")).IsTrue().Because(r.Dump());

        // The bar the fixed pivot failed: an innocent MULTI-LINE arm survives a gate trip
        // caused by a different multi-line arm.
        await Assert.That(r.Catalog.Any(m => m.StartLine == 5 && m.EndLine == 6))
            .IsTrue().Because($"the innocent multi-line `&&` site was eaten by the pivot:\n{r.Dump()}");

        await Live(r, "Probe.P",
        [
            ("innocent", [1, 1]), ("innocent", [1, 0]), ("innocent", [0, 1]),
            ("guilty", [Array.Empty<int>(), 0]), ("guilty", [new[] { 1 }, 0]), ("guilty", [new[] { 1 }, 5]),
        ]);
    }

    [Test]
    public async Task Two_independent_culprits_are_both_found_without_costing_the_file()
    {
        var r = await Narrowed(TwoCulprits, kept: 10, dropped: 2);

        // One culprit per side of the pivot: the multi-line `&&` (line 9-10) and the
        // single-line `b` forcing on line 10. Their site's other three arms — all on
        // line 9, which the splice does not widen past anything — stay.
        await Assert.That(r.Catalog.Any(m => m.MethodName == "guilty" && m.StartLine == 9))
            .IsTrue().Because($"the guilty function lost arms that were never implicated:\n{r.Dump()}");
        await Assert.That(r.Catalog.Any(m => m.MethodName == "guilty" && m.EndLine == 10))
            .IsFalse().Because($"an arm on the widened line survived:\n{r.Dump()}");
        await Assert.That(r.Catalog.Count(m => m.MethodName == "innocent")).IsEqualTo(7).Because(r.Dump());

        await Live(r, "Probe.P",
        [
            ("innocent", [1, 1]), ("innocent", [1, 0]), ("innocent", [0, 1]),
            ("guilty", [0, true, 0]), ("guilty", [1, true, 0]), ("guilty", [1, false, 5]),
        ]);
    }

    [Test]
    public async Task A_single_line_culprit_is_found_with_the_multi_line_pivot_clean()
    {
        var r = await Narrowed(GuiltySingleLine, kept: 7, dropped: 2);

        // `n > 0` on line 7 is the whole drop; every arm of the multi-line `ok` binding
        // survives, including the multi-line `&&` site itself.
        await Assert.That(r.Catalog.Any(m => m.StartLine == 7)).IsFalse().Because(r.Dump());
        await Assert.That(r.Catalog.Any(m => m.StartLine == 5 && m.EndLine == 6))
            .IsTrue().Because($"the multi-line pivot was clean and still cost its arms:\n{r.Dump()}");

        await Live(r, "Probe.P",
            [("g", [1, 1, 0]), ("g", [1, 0, 0]), ("g", [0, 1, 0]), ("g", [1, 1, 5])]);
    }

    /// <summary>
    /// Rewrite, then assert the gate narrowed once and nothing downstream had to clean up
    /// after it: exactly one parse-gate drop of <paramref name="dropped"/> arms, no
    /// whole-file revert, and no backstop drop (the kept set has to be COMPILABLE, not
    /// merely parseable).
    /// </summary>
    private static async Task<Rewritten> Narrowed(string source, int kept, int dropped)
    {
        var r = Snippets.Rewrite(source);
        await Assert.That(r.Catalog.Count).IsEqualTo(kept).Because(r.Dump());
        await Assert.That(r.Log.Count(l => l.Contains($"parse gate dropped {dropped} of ")))
            .IsEqualTo(1).Because($"expected one narrowing of {dropped} arm(s):\n{r.Dump()}");
        await Assert.That(r.Log.Any(l => l.Contains("reverted")))
            .IsFalse().Because($"a whole-file revert survived the narrowing:\n{r.Dump()}");
        await Assert.That(r.Log.Any(l => l.Contains("backstop dropped")))
            .IsFalse().Because($"the gate kept an arm the real fsc then refused:\n{r.Dump()}");
        return r;
    }

    /// <summary>
    /// The two bars a narrowing can fake: inert at baseline (the kept splice changed no
    /// behaviour) and live per mutant (every arm it kept is a real, observable mutant and
    /// not a phantom).
    /// </summary>
    private static async Task Live(Rewritten r, string type, List<(string Method, object?[] Args)> grid)
    {
        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        object? Probe(System.Reflection.Assembly asm, (string Method, object?[] Args) p) =>
            Snippets.Call(asm, type, p.Method, p.Args);

        foreach (var p in grid)
        {
            await Assert.That(Probe(mutated, p)).IsEqualTo(Probe(pristine, p)).Because(
                $"baseline divergence at {p.Method} — the narrowed splice changed inactive behaviour:\n{r.Dump()}");
        }

        foreach (var m in r.Catalog)
        {
            using var _ = new Activation(m.Id);
            var flipped = grid.Any(p => !Equals(Probe(mutated, p), Probe(pristine, p)));
            await Assert.That(flipped).IsTrue().Because(
                $"mutant #{m.Id} (`{m.Symbol}` in {m.MethodName} at {m.StartLine},{m.StartColumn}) never diverged — phantom:\n{r.Dump()}");
        }
    }
}
