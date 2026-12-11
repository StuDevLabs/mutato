using Mutato;

namespace FscRewriter.Tests;

/// <summary>
/// Shapes where a row's arm cannot compile and only the operands or the enclosing builder say
/// so: subtracting two points in time, composing with a function that is never <c>A -&gt; A</c>,
/// and the operator lines and join relation of a <c>query { }</c>. Each is screened at
/// collection, so the backstop drops nothing; each sits beside a near-miss that must keep its
/// mutant.
/// </summary>
public class OperandScreenTests
{
    private const string Shapes = """
        namespace Probe

        open System

        module Dates =
            let ageSeconds (now: DateTimeOffset) (createdAt: DateTimeOffset) = (now - createdAt).TotalSeconds
            let sinceNow (createdAt: DateTime) = (DateTime.UtcNow - createdAt).TotalHours
            let earlier (now: DateTime) = now - TimeSpan.FromHours 1.0

        module Composed =
            let lift (f: int -> string) : int -> string option = f >> Some
            let joinNonBlank (parts: string option list) =
                parts
                |> List.choose id
                |> List.filter (String.IsNullOrWhiteSpace >> not)
                |> String.concat " · "
            let inc (x: int) = x + 1
            let dbl (x: int) = x * 2
            let pinned: int -> int = inc >> dbl

        module Queries =
            type Line = { Id: int; InvoiceId: int; Amount: decimal }
            type Invoice = { Id: int; Number: string }
            type Request = { Status: string; CompletedAt: Nullable<DateTimeOffset> }

            let numbersWithPositiveLines (lines: Line list) (invoices: Invoice list) =
                query {
                    for line in lines do
                        join invoice in invoices on (line.InvoiceId + 1 = invoice.Id)
                        where (line.Amount > 0m)
                        select invoice.Number
                        distinct
                }
                |> Seq.toList

            let finishedBefore (before: DateTimeOffset) (rows: Request list) =
                query {
                    for row in rows do
                        where (
                            (row.Status = "Succeeded" || row.Status = "Failed")
                            && row.CompletedAt.Value < before
                        )
                        select row
                }
                |> Seq.length
        """;

    [Test]
    public async Task Every_offered_arm_compiles_and_the_near_misses_keep_theirs()
    {
        var r = Snippets.Rewrite(Shapes);

        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());

        IEnumerable<CatalogMutant> In(string method, string category) =>
            r.Catalog.Where(m => m.MethodName == method && m.Category == category);

        // Two points in time subtract to a TimeSpan and have no `+`; a point minus a TimeSpan does.
        await Assert.That(In("ageSeconds", "Arithmetic").Any()).IsFalse().Because(r.Dump());
        await Assert.That(In("sinceNow", "Arithmetic").Any()).IsFalse().Because(r.Dump());
        await Assert.That(In("earlier", "Arithmetic").Select(m => m.To).SequenceEqual(["+"])).IsTrue()
            .Because(r.Dump());

        await Assert.That(In("lift", "Composition").Any()).IsFalse().Because(r.Dump());
        await Assert.That(In("joinNonBlank", "Composition").Any()).IsFalse().Because(r.Dump());
        await Assert.That(In("pinned", "Composition").Count()).IsEqualTo(1).Because(r.Dump());

        // A query's lines are operators, not statements; its join relation must stay `=`, while
        // the operands inside the relation and the `where` condition are ordinary expressions.
        var queries = r.Catalog.Where(m => m.MethodName is "numbersWithPositiveLines" or "finishedBefore").ToList();
        await Assert.That(queries.Any(m => m.Category == "BlockRemoval")).IsFalse().Because(r.Dump());
        await Assert.That(In("numbersWithPositiveLines", "Equality").Any()).IsFalse().Because(r.Dump());
        await Assert.That(In("numbersWithPositiveLines", "Arithmetic").Select(m => m.To).SequenceEqual(["-"]))
            .IsTrue().Because(r.Dump());
        await Assert.That(In("numbersWithPositiveLines", "Comparison").Count()).IsEqualTo(2).Because(r.Dump());
        await Assert.That(In("finishedBefore", "Comparison").Count()).IsEqualTo(2).Because(r.Dump());
        await Assert.That(In("finishedBefore", "Logical").Count()).IsEqualTo(2).Because(r.Dump());
    }

    [Test]
    public async Task A_name_annotated_as_another_type_elsewhere_is_not_taken_for_a_point_in_time()
    {
        var r = Snippets.Collect("""
            module Probe.Shadow

            open System

            let stamp (x: DateTime) (y: DateTime) = compare x y
            let gap (x: int) (y: int) = x - y
            """);

        await Assert.That(r.Catalog.Count(m => m.MethodName == "gap" && m.Category == "Arithmetic")).IsEqualTo(1)
            .Because(r.Dump());
    }

    [Test]
    public async Task Statement_removal_still_reaches_the_lines_of_other_computation_expressions()
    {
        var r = Snippets.Collect("""
            module Probe.Effects

            let log = ResizeArray<string>()

            let run () =
                async {
                    log.Add "start"
                    return log.Count
                }
            """);

        await Assert.That(r.Catalog.Count(m => m.Category == "BlockRemoval")).IsEqualTo(1).Because(r.Dump());
    }
}
