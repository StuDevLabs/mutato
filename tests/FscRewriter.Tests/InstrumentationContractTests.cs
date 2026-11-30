using Mutato;

namespace FscRewriter.Tests;

/// <summary>
/// Every gated-operator name fsc-mutato honours (<see cref="GatedOperators.HonouredBy"/>) activates the F# row that
/// claims it: a row that reads the wrong <c>GatedOperator</c> would look exactly like one that found nothing to mutate
/// (the gap MutationConfigTests names but cannot cover from the C# side alone).
/// </summary>
public class InstrumentationContractTests
{
    private const string Rows = """
        namespace Probe

        open System

        module Contract =
            let verbs () : string list = [ "GET"; "HEAD" ]
            let clamp (x: int) : string = if x > 3 then "big" else "small"
            let orElse (o: int option) : int = Option.defaultValue 9 o
            let blank (s: string) : bool = String.IsNullOrEmpty s
            let route (c: char) : int =
                match c with
                | 'i' -> 1
                | _ -> 0
        """;

    /// <summary>ONE compile with every canonical name on: each F# row only fires on its own
    /// <c>GatedOperator</c>, so seeing all five rows emit proves each one reads the right flag.</summary>
    [Test]
    public async Task Every_canonical_gated_name_activates_its_fsharp_row()
    {
        var csv = GatedOperators.Csv(GatedOperators.All.ToHashSet());
        var r = Snippets.Collect(Rows, gatedOps: csv);

        foreach (var category in new[] { "CollectionLiteral", "PatternConstant", "ForcedConditional", "OptionDefault" })
        {
            await Assert.That(r.Catalog.Any(m => m.Category == category)).IsTrue()
                .Because($"a canonical gated name failed to activate the {category} row via `{csv}`:\n{r.Dump()}");
        }

        // blank-predicates shares tranche 3's StringMethod category — key on the swap.
        await Assert.That(r.Catalog.Any(m => m.To == "IsNullOrWhiteSpace")).IsTrue()
            .Because($"`{GatedOperators.BlankPredicates}` failed to activate the IsNullOrEmpty swap:\n{r.Dump()}");
    }
}
