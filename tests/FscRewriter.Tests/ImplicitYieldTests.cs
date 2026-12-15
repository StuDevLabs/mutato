namespace FscRewriter.Tests;

/// <summary>
/// Row 14 (BlockRemoval) against F#'s implicit yields. In a <c>seq { }</c>, or in any builder
/// with a <c>Yield</c>, a body with no explicit <c>yield</c> yields every non-unit line, so
/// <c>seq { 1 ⏎ 2 ⏎ 3 }</c> is three elements and not two discarded statements and a result.
/// The parser cannot tell them apart: both are a <c>SynExpr.Sequential</c>. A removal schema
/// on such a line is <c>do (if … then () else ignore (1))</c>, which is unit, so the line stops
/// being a yield and the value is lost with NO mutant active. That compiles cleanly, so
/// nothing downstream ever sees it.
/// </summary>
public class ImplicitYieldTests
{
    private const string Yields = """
        namespace Probe

        module Yields =
            let total () =
                seq {
                    1
                    2
                    3
                }
                |> Seq.sum

            type TextBuilder() =
                member _.Yield(s: string) = s
                member _.Combine(a: string, b: string) = a + b
                member _.Delay(f: unit -> string) = f ()
                member _.Zero() = ""

            let text = TextBuilder()

            let letters () =
                text {
                    "a"
                    "b"
                    "c"
                }

            let nested (flag: bool) =
                seq {
                    if flag then
                        10
                        20
                    for x in 1..2 do
                        x
                        x * 100
                    3
                }
                |> Seq.sum

            let listed (flag: bool) =
                [
                    1
                    if flag then
                        10
                        20
                    3
                ]
                |> List.sum

            let arrayed (flag: bool) =
                [|
                    1
                    if flag then
                        10
                        20
                    3
                |]
                |> Array.sum

            let counted () =
                let hits = ref 0
                let xs =
                    seq {
                        hits.Value <- hits.Value + 1
                        5
                        7
                    }
                    |> Seq.toList
                hits.Value * 1000 + List.sum xs
        """;

    private static readonly (string Method, object?[] Args)[] Probes =
    [
        ("total", []),
        ("letters", []),
        ("nested", [true]),
        ("nested", [false]),
        ("listed", [true]),
        ("listed", [false]),
        ("arrayed", [true]),
        ("arrayed", [false]),
        ("counted", []),
    ];

    [Test]
    public async Task Implicit_yields_keep_their_values_with_no_mutant_active()
    {
        var r = Snippets.Rewrite(Yields);
        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        foreach (var (method, args) in Probes)
        {
            var want = Snippets.Call(pristine, "Probe.Yields", method, args);
            var got = Snippets.Call(mutated, "Probe.Yields", method, args);
            await Assert.That(got).IsEqualTo(want).Because(
                $"{method}({string.Join(", ", args)}) changed with no mutant active:\n{r.Dump()}");
        }
    }

    [Test]
    public async Task An_implicit_yield_is_not_offered_as_a_statement_removal()
    {
        var r = Snippets.Collect(Yields);

        // Only the assignment is a statement: it is unit, so it is not yielded even where
        // implicit yields are on, and removing it is a real mutant.
        var removals = r.Catalog.Where(m => m.Category == "BlockRemoval").Select(m => m.LineText.Trim()).ToHashSet();
        await Assert.That(removals.SetEquals(["hits.Value <- hits.Value + 1"])).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task A_unit_statement_inside_a_seq_is_still_removed()
    {
        var r = Snippets.Rewrite(Yields);
        var removal = r.Catalog.Single(m => m.Category == "BlockRemoval");

        var mutated = r.LoadMutated();
        await Assert.That(Snippets.Call(mutated, "Probe.Yields", "counted", [])).IsEqualTo(1012);

        using var _ = new Activation(removal.Id);
        await Assert.That(Snippets.Call(mutated, "Probe.Yields", "counted", [])).IsEqualTo(12).Because(
            $"the removal never took effect:\n{r.Dump()}");
    }
}
