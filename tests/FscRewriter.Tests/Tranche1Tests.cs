namespace FscRewriter.Tests;

/// <summary>
/// Tranche 1 of <c>docs/ROADMAP-MUTATORS-FSHARP.md</c> (#187), rows 2–9 — everything the
/// untyped AST can carry once M2/M3/M5 are in. Row 1 (String literal) shipped with M5 and
/// lives in <see cref="CarveOutTests"/>; row 4 (the relational boundary set) shipped with
/// M2 and lives in <see cref="ActivationTests"/>.
/// <para>
/// Four rows replace the site's WHOLE slice rather than an operator token inside it —
/// <c>not e</c> → <c>e</c>, <c>Some e</c> → <c>None</c>, a forced connective operand, a
/// forced guard. That is the shape with a phantom trap in it: a nested child candidate
/// breaks the slice into gaps that each hold only part of the replacement, so the naive
/// render emits original source in every gap and the arm reads exactly like the original.
/// <c>notted</c> puts a whole-span row (row 6) directly around two more (row 5) and two
/// operator sites, so the per-mutant liveness sweep below is what pins that.
/// </para>
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class Tranche1Tests
{
    private const string Rows = """
        namespace Probe

        module T1 =
            let flag () = true
            let sep () = '/'
            let notted (a: bool) (b: bool) = not (a && b)
            let template (name: string) = "hi " + name
            let opt (n: int) : int option = if n > 0 then Some n else None
            let classify (n: int) =
                match n with
                | 0 -> "zero"
                | v when v > 5 -> "big"
                | _ -> "small"
        """;

    // Boundary-covering per row: `notted` needs all four bool pairs to separate `&&` from
    // its two operand forcings and from the `not` removal; `classify` needs 1/5/6 and `opt`
    // needs 0 to separate the guard pair and the Option flip from the three relational arms
    // riding on the same condition — a boundary shift diverges only AT the boundary.
    private static List<(string Method, object?[] Args)> Grid() =>
    [
        ("flag", []), ("sep", []),
        ("notted", [true, true]), ("notted", [true, false]), ("notted", [false, true]), ("notted", [false, false]),
        ("template", ["bob"]),
        ("opt", [1]), ("opt", [0]), ("opt", [-1]),
        ("classify", [0]), ("classify", [1]), ("classify", [5]), ("classify", [6]),
    ];

    [Test]
    public async Task Every_tranche_1_row_is_catalogued_inert_and_live()
    {
        var r = Snippets.Rewrite(Rows);

        // Row by row, keyed on the catalog columns the report renders.
        async Task Row(string category, string method, params string[] replacements)
        {
            var got = r
                .Catalog
                .Where(m => m.Category == category && m.MethodName == method)
                .Select(m => m.To)
                .ToHashSet();
            await Assert.That(got.SetEquals(replacements)).IsTrue().Because(
                $"{category}/{method} produced [{string.Join(", ", got)}], expected [{string.Join(", ", replacements)}]:\n{r.Dump()}");
        }

        await Row("Boolean", "flag", "false"); // row 2
        await Row("Char", "sep", @"'\000'"); // row 3
        await Row("LogicalOperand", "notted", "true"); // row 5 — both operands, same replacement
        await Row("Unary", "notted", "(a && b)"); // row 6
        await Row("StringConcat", "template", @"name + ""hi """); // row 7
        await Row("Option", "opt", "None"); // row 8
        await Row("Guard", "classify", "true", "not (v > 5)"); // row 9

        // Row 5 replaces an OPERAND, so it must land on both sides of the `&&`, not once.
        await Assert.That(r.Catalog.Count(m => m.Category == "LogicalOperand")).IsEqualTo(2).Because(r.Dump());

        // Nothing reached the backstop: every row above is screened or type-total at
        // collection. A drop here would mean a row is leaning on the compile gate, which on
        // F# risks the whole file (M5's law).
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        object? Probe(System.Reflection.Assembly asm, (string Method, object?[] Args) p) =>
            Snippets.Call(asm, "Probe.T1", p.Method, p.Args);

        foreach (var p in Grid())
        {
            await Assert.That(Probe(mutated, p)).IsEqualTo(Probe(pristine, p)).Because(
                $"baseline divergence at {p.Method}({string.Join(", ", p.Args)}) — instrumentation changed inactive behaviour");
        }

        foreach (var m in r.Catalog)
        {
            using var _ = new Activation(m.Id);
            var flipped = Grid().Any(p => !Equals(Probe(mutated, p), Probe(pristine, p)));
            await Assert.That(flipped).IsTrue().Because(
                $"mutant #{m.Id} (`{m.Symbol}` at {m.StartLine},{m.StartColumn}) never diverged — catalogued but dead:\n{r.Dump()}");
        }
    }

    [Test]
    public async Task Some_is_taken_in_expression_position_only()
    {
        // `Some` in a PATTERN is a SynPat, which the expression walk never reaches — but
        // that is a property of the walk, not something the row states, and a future walk
        // change could quietly start collecting it. A pattern mutated to `None` would
        // change which arm fires while reading as an Option-construction mutant.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Opts =
                let unwrap (o: int option) =
                    match o with
                    | Some v -> v
                    | None -> 0
                let wrap (n: int) : int option = Some n
            """);

        var opts = r.Catalog.Where(m => m.Category == "Option").ToList();
        await Assert.That(opts.Select(m => m.MethodName).ToHashSet().SetEquals(["wrap"])).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task ValueOption_is_row_8_in_its_struct_spelling()
    {
        // #281 — the whole operator set was ranked on Giraffe, which holds zero `ValueSome`,
        // so row 8 shipped keyed on the identifier `Some` alone while `voption`-first
        // libraries went unmutated (FSharp.SystemTextJson: 62 `ValueSome` against 8 `Some`,
        // and 3 Option mutants in a 644-mutant catalog). The law is row 8's exactly —
        // `ValueSome : 'a -> 'a voption` against `ValueNone : 'a voption`, so the arm is
        // type-identical to the slice it replaces and the row stays type-total.
        //
        // The pattern half is pinned as an ABSENCE for the same reason `Some`'s is (#191's
        // law: a schema is an expression, so no pattern position is spliceable), and the two
        // option types must never cross — a `ValueSome` mutated to a bare `None` is an
        // FS0001 the backstop would pay for a whole file, so the replacement is read off the
        // site's own identifier rather than from one constant.
        //
        // The piped constructions are pinned as absences too: the site is a JUXTAPOSED
        // application, so `x |> ValueSome` and `ValueSome <| x` are applications of the
        // operator, not of `ValueSome`, and the row does not fire on either. That has
        // always been true of `Some` and is unchanged here — but it is a property of the
        // walk rather than something the row states, so it is fixtured rather than assumed.
        var r = Snippets.Rewrite("""
            namespace Probe

            module VOpts =
                let wrap (n: int) : int voption = ValueSome n
                let pipedForward (n: int) : int voption = n |> ValueSome
                let pipedBack (n: int) : int voption = ValueSome <| n
                let unwrap (o: int voption) : int =
                    match o with
                    | ValueSome v -> v
                    | ValueNone -> -1
                let roundTrip (n: int) : int = unwrap (wrap n)
                let has (n: int) : bool = ValueOption.isSome (wrap n)
            """);

        var opts = r.Catalog.Where(m => m.Category == "Option").ToList();
        await Assert.That(opts.Select(m => $"{m.MethodName}: {m.Symbol}").ToHashSet()
            .SetEquals(["wrap: ValueSome n  ->  ValueNone"])).IsTrue().Because(r.Dump());

        // Row 10's sibling table is shared rather than duplicated — `ValueOption` carries the
        // same four names at the same shapes — so it comes along for a table entry.
        await Assert.That(r.Catalog.Where(m => m.Category == "ModuleFn").Select(m => m.To).ToHashSet()
            .SetEquals(["isNone"])).IsTrue().Because(r.Dump());

        // Type-total means nothing reaches a gate: a drop here is a defect, not a cost.
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();
        List<(string Method, object?[] Args)> grid =
            [("roundTrip", [1]), ("roundTrip", [0]), ("has", [1])];

        object? Probe(System.Reflection.Assembly asm, (string Method, object?[] Args) p) =>
            Snippets.Call(asm, "Probe.VOpts", p.Method, p.Args);

        foreach (var p in grid)
        {
            await Assert.That(Probe(mutated, p)).IsEqualTo(Probe(pristine, p)).Because(
                $"baseline divergence at {p.Method} — instrumentation changed inactive behaviour");
        }

        foreach (var m in r.Catalog)
        {
            using var _ = new Activation(m.Id);
            var flipped = grid.Any(p => !Equals(Probe(mutated, p), Probe(pristine, p)));
            await Assert.That(flipped).IsTrue().Because(
                $"mutant #{m.Id} (`{m.Symbol}`) never diverged — catalogued but dead:\n{r.Dump()}");
        }
    }

    [Test]
    public async Task Replacements_equal_to_their_original_are_never_catalogued()
    {
        // The phantom filter, exercised where each row would otherwise produce one: a guard
        // already spelled `true` has no removal mutant (only the negation), and `'\000'` has
        // no emptier char. Both are catalogued-but-unkillable if the filter is dropped —
        // the same class as M1's duplicate candidates, reached from the other side.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Phantom =
                let pick (n: int) =
                    match n with
                    | v when true -> v
                    | _ -> 0
                let nul () = '\000'
            """);

        await Assert.That(r.Catalog.Where(m => m.Category == "Guard").Select(m => m.To).ToHashSet()
            .SetEquals(["not (true)"])).IsTrue().Because(r.Dump());
        await Assert.That(r.Catalog.Any(m => m.Category == "Char")).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task Rows_sharing_one_span_all_survive_deduplication()
    {
        // Four tranche-1 rows replace a site's WHOLE slice, so `OpStart == Start` for all of
        // them and position alone stops identifying a mutation. `not a` sitting in a `&&`
        // operand is row 6 AND row 5 over the same characters; `when not flag` is row 6 AND
        // row 9. Keyed on position only, the collector silently kept whichever the walk
        // reached first — a real mutant lost per site, and lost in the one way nothing
        // downstream can see (no drop, no revert, just a smaller catalog).
        var r = Snippets.Rewrite("""
            namespace Probe

            module Collide =
                let both (a: bool) (b: bool) = not a && b
                let pick (n: int) (flag: bool) =
                    match n with
                    | 0 -> 0
                    | v when not flag -> v
                    | v -> -v
            """);

        var atNotA = r
            .Catalog
            .Where(m => m.MethodName == "both" && m.Op == "not a")
            .Select(m => m.Category)
            .ToHashSet();
        await Assert.That(atNotA.SetEquals(["Unary", "LogicalOperand"])).IsTrue().Because(r.Dump());

        var atGuard = r
            .Catalog
            .Where(m => m.MethodName == "pick" && m.Op == "not flag")
            .Select(m => m.Category)
            .ToHashSet();
        await Assert.That(atGuard.SetEquals(["Unary", "Guard"])).IsTrue().Because(r.Dump());

        // …and each is still individually selectable through the nesting the collision
        // created: same span means one row's schema is rendered INSIDE the other's `else`.
        var mutated = r.LoadMutated();
        foreach (var m in r.Catalog.Where(m => m.MethodName == "both"))
        {
            using var _ = new Activation(m.Id);
            var flipped = new[] { (true, true), (true, false), (false, true), (false, false) }
                .Any(p => !Equals(Snippets.Call(mutated, "Probe.Collide", "both", [p.Item1, p.Item2]),
                                  Snippets.Call(r.LoadPristine(), "Probe.Collide", "both", [p.Item1, p.Item2])));
            await Assert.That(flipped).IsTrue().Because($"#{m.Id} (`{m.Symbol}`) is dead:\n{r.Dump()}");
        }
    }

    [Test]
    public async Task Concat_of_textually_identical_operands_is_skipped()
    {
        // `s + s` swaps to itself. Type-valid, catalogued, and killable by nothing.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Doubled =
                let twice (s: string) = "ab" + "ab"
                let once (s: string) = "ab" + "cd"
            """);

        var swaps = r.Catalog.Where(m => m.Category == "StringConcat").ToList();
        await Assert.That(swaps.Select(m => m.MethodName).ToHashSet().SetEquals(["once"])).IsTrue().Because(r.Dump());
    }
}
