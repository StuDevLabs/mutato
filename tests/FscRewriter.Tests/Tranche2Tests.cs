namespace FscRewriter.Tests;

/// <summary>
/// Tranche 2 of <c>docs/ROADMAP-MUTATORS-FSHARP.md</c>, rows 10, 11 and 14 — the
/// module-function sibling swap, pipeline-stage removal, and the F# BlockRemoval. All three
/// key on a MODULE-QUALIFIED name, which is what lets them ship untyped: the qualifier names
/// the signature, so `List.exists` → `List.forall` is a textual swap between two functions
/// that differ only in behaviour.
/// <para>
/// Row 11 and row 14 are whole-span rows (the site's entire slice is replaced), so they
/// inherit tranche 1's phantom trap — see <see cref="Tranche1Tests"/>. Row 11 additionally
/// nests INSIDE row 10 on the same pipeline (`xs |> List.sortDescending` carries a stage
/// removal, and the `sortDescending` token inside it carries a sibling swap), which the
/// per-mutant liveness sweep below is what pins.
/// </para>
/// </summary>
public class Tranche2Tests
{
    private const string Rows = """
        namespace Probe

        module T2 =
            let anyBig (a: int[]) = List.ofArray a |> List.exists (fun x -> x > 5)
            let firstBig (a: int[]) = List.ofArray a |> List.tryFind (fun x -> x > 5)
            let boxed (n: int) = Option.isNone (Some n)
            let okay (n: int) = Result.isOk (Ok n)
            let topTwo (a: int[]) = List.ofArray a |> List.sortDescending |> List.truncate 2
            let evens (a: int[]) = List.ofArray a |> List.filter (fun x -> x % 2 = 0) |> List.length
            let counted (a: int[]) =
                let acc = ResizeArray<int>()
                for x in a do acc.Add x
                acc.Count
        """;

    // Boundary-covering per row, as tranche 1's grid is: the three relational arms riding on
    // `x > 5` diverge only AT the boundary, so 5 and 6 are both needed to separate them from
    // each other and from the sibling swap sharing the same call.
    private static List<(string Method, object?[] Args)> Grid() =>
    [
        ("anyBig", [new[] { 1, 9 }]), ("anyBig", [new[] { 5 }]), ("anyBig", [new[] { 6 }]),
        ("firstBig", [new[] { 9, 7 }]), ("firstBig", [new[] { 5 }]), ("firstBig", [new[] { 6 }]),
        ("boxed", [1]),
        ("okay", [1]),
        ("topTwo", [new[] { 1, 3, 2 }]),
        ("evens", [new[] { 1, 2, 3 }]),
        ("counted", [new[] { 1, 2, 3 }]),
    ];

    [Test]
    public async Task Every_tranche_2_row_is_catalogued_inert_and_live()
    {
        var r = Snippets.Rewrite(Rows);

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

        // Row 10 — the swap replaces the FUNCTION token only; the rest of the call stands.
        await Row("ModuleFn", "anyBig", "forall");
        await Row("ModuleFn", "firstBig", "tryFindBack");
        await Row("ModuleFn", "boxed", "isSome");
        await Row("ModuleFn", "okay", "isError");
        await Row("ModuleFn", "topTwo", "sort");

        // Row 11 — the site is the INNER pipe and the replacement is its own left side, so
        // `topTwo` carries two: one per stage in the two-stage chain.
        await Assert.That(r.Catalog.Count(m => m.Category == "Pipeline" && m.MethodName == "topTwo"))
            .IsEqualTo(2).Because(r.Dump());
        await Row("Pipeline", "evens", "List.ofArray a");

        // Row 14 — the F# BlockRemoval.
        await Row("BlockRemoval", "counted", "()");

        // Nothing reached the backstop: every row is screened or type-total at collection.
        // A drop here means a row is leaning on the compile gate, which on F# risks the
        // whole file (M5's law).
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        object? Probe(System.Reflection.Assembly asm, (string Method, object?[] Args) p) =>
            Snippets.Call(asm, "Probe.T2", p.Method, p.Args);

        foreach (var p in Grid())
        {
            await Assert.That(Probe(mutated, p)).IsEqualTo(Probe(pristine, p)).Because(
                $"baseline divergence at {p.Method} — instrumentation changed inactive behaviour");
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
    public async Task Statement_removal_survives_a_computation_expression()
    {
        // Row 14's site IS a statement, which no other row's is — and a computation
        // expression has opinions about statements that plain code does not. Two of them,
        // both found in the corpus, both silent until the compile:
        //  * a bare parenthesised expression as a CE statement is FS0792 ("ambiguous as
        //    part of a computation expression"), which is why the schema is spelled
        //    `do (if …)` rather than `(if …)`;
        //  * `do!`/`let!`/`yield` are not expressions at all, so no wrapper makes them
        //    legal (FS0750) — and `if c then do! x` shows the screen has to test what a
        //    head CONTAINS, not just what it is.
        var r = Snippets.Rewrite("""
            namespace Probe

            open System.Threading.Tasks

            module Ce =
                let run (n: int) : Task<int> =
                    task {
                        let mutable acc = 0
                        if n > 0 then
                            do! Task.Delay 0
                        acc <- acc + n
                        do! Task.Delay 0
                        return acc
                    }
            """);

        // The mutated dll compiled at all — Snippets.Rewrite throws otherwise — which is
        // the assertion FS0792 and FS0750 would each have broken.
        var removals = r.Catalog.Where(m => m.Category == "BlockRemoval").ToList();
        await Assert.That(removals.Select(m => m.LineText.Trim()).ToHashSet().SetEquals(["acc <- acc + n"]))
            .IsTrue().Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());

        static int Result(System.Reflection.Assembly asm, int n)
        {
            var task = Snippets.Call(asm, "Probe.Ce", "run", [n])!;
            return (int)task.GetType().GetProperty("Result")!.GetValue(task)!;
        }

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();
        await Assert.That(Result(mutated, 5)).IsEqualTo(Result(pristine, 5)).Because("inactive behaviour changed");

        using var _ = new Activation(removals.Single().Id);
        await Assert.That(Result(mutated, 5)).IsEqualTo(0).Because(
            $"the statement removal never took effect:\n{r.Dump()}");
    }

    [Test]
    public async Task Statement_removal_screens_a_head_holding_a_let_bang_or_use_bang()
    {
        // FCS spells `let!` and `use!` as a plain `LetOrUse` with `IsBang` set, so a screen that
        // found CE keywords by case name alone let a loop holding one through: its schema put
        // the `let!` inside `do (if … else ignore (…))`, outside the builder (FS0750).
        var r = Snippets.Collect("""
            namespace Probe

            open System
            open System.Collections.Generic
            open System.Threading.Tasks

            module Ce =
                let fetch (n: int) = task { return n * 2 }

                let collect (items: int list) =
                    task {
                        let local = List<int>()
                        local.Clear()

                        for batch in items |> List.chunkBySize 2 do
                            let! fetched = batch |> List.map fetch |> Task.WhenAll
                            local.AddRange fetched
                            local.Sort()

                        while local.Count > 10 do
                            use! d = Task.FromResult({ new IDisposable with member _.Dispose() = () })
                            local.RemoveAt 0
                            local.Sort()

                        return local.Count
                    }
            """);

        // The loops are screened; the statements inside them, which hold no bang, are not.
        var removals = r.Catalog.Where(m => m.Category == "BlockRemoval").Select(m => m.LineText.Trim()).ToHashSet();
        await Assert.That(removals.SetEquals(["local.Clear()", "local.AddRange fetched", "local.RemoveAt 0"]))
            .IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task Sibling_pairs_whose_signatures_differ_are_not_in_the_table()
    {
        // Two of the roadmap's fourteen pairs were ranked from name symmetry rather than
        // from signatures, and neither type-checks: `foldBack` takes its folder's arguments
        // the other way round, and `except` takes the items to remove rather than a
        // predicate. A pair that only sometimes compiles is the worst kind for F#, where one
        // bad candidate costs every other mutant in its file.
        var r = Snippets.Collect("""
            namespace Probe

            module Pairs =
                let sum (a: int[]) = List.fold (fun s x -> s + x) 0 (List.ofArray a)
                let kept (a: int[]) = List.filter (fun x -> x > 0) (List.ofArray a)
                let listed (a: int[]) = List.ofArray a
            """);

        await Assert.That(r.Catalog.Any(m => m.Category == "ModuleFn")).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task Comprehension_elements_are_not_statements()
    {
        // `[ a; b ]` parses as a Sequential, exactly like `printfn "a"; f ()`, and nothing
        // about the node says which it is. Row 14 replacing the head with `()` would turn
        // `[ 1; 2 ]` into `[ (); 2 ]` — a type error, and on F# a type error risks the whole
        // file, so the screen runs at collection rather than at the backstop.
        var r = Snippets.Collect("""
            namespace Probe

            module Lists =
                let pair (a: int) (b: int) = [ a; b ]
                let arr (a: int) (b: int) = [| a; b |]
                let yielded (a: int) = [ yield a; yield a + 1 ]
                let statements (a: int) =
                    let acc = ResizeArray<int>()
                    acc.Add a
                    acc.Count
            """);

        var removals = r.Catalog.Where(m => m.Category == "BlockRemoval").Select(m => m.MethodName).ToHashSet();
        await Assert.That(removals.SetEquals(["statements"])).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task Diagnostic_statements_are_not_removed()
    {
        // The M5 registry's second consumer, read as CALLS this time rather than as the
        // arguments of one: a statement that only writes human-facing text is one no
        // assertion inspects, so removing it manufactures a survivor.
        var r = Snippets.Collect("""
            namespace Probe

            module Logging =
                let noisy (a: int) =
                    printfn "value %d" a
                    a + 1
                let real (a: int) =
                    ignore (a + 1)
                    a + 2
            """);

        var removals = r.Catalog.Where(m => m.Category == "BlockRemoval").Select(m => m.MethodName).ToHashSet();
        await Assert.That(removals.SetEquals(["real"])).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task Only_exactly_endomorphic_stages_are_removed()
    {
        // A whole-span replacement becomes one ARM of an `if`, so it has to be
        // type-IDENTICAL to the slice it replaces — not merely acceptable to whatever
        // consumes the site. `List.*`/`Array.*` stages take the collection they return, so
        // the two arms agree. `Seq.*` takes `#seq` and returns `seq`: F# coerces the `int[]`
        // into the ORIGINAL call happily, and then the arms come out `int array` against
        // `int seq` and the site does not compile. Position in the chain has nothing to do
        // with it — this failed on a mid-chain stage, feeding a plain application.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Seqs =
                let midChain (a: int[]) = a |> Seq.filter (fun x -> x > 0) |> Seq.length
                let tail (a: int[]) : seq<int> = Seq.ofArray a |> Seq.filter (fun x -> x > 0)
                let listTail (a: int[]) = List.ofArray a |> List.rev
                let arrayStage (a: int[]) = a |> Array.filter (fun x -> x > 0) |> Array.length
            """);

        var stages = r.Catalog.Where(m => m.Category == "Pipeline").Select(m => m.MethodName).ToHashSet();
        await Assert.That(stages.SetEquals(["listTail", "arrayStage"])).IsTrue().Because(r.Dump());

        // …and the screen has to run at COLLECTION: the same shape reaching the backstop is
        // a compile error, and on F# a compile error is charged to the whole file.
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task Non_unit_statement_heads_are_removed_without_reaching_the_backstop()
    {
        // A sequential head need not be `unit`: a non-unit head is only an FS0020 *warning*
        // in the original (`sb.Append x` returns the builder, `set.Add k` a bool), so such
        // code compiles and row 14 must handle it. The mutated arm is `()` (unit) while the
        // original arm is the head's own type, so a bare `if … then () else <head>` fails to
        // unify (FS0001) — which on F# reverts the WHOLE FILE, dropping every mutant in it.
        // `ElseWrap`'s `ignore (…)` collapses the original arm to `unit`, so the schema
        // type-checks whatever the head returns.
        var r = Snippets.Rewrite("""
            namespace Probe

            module NonUnit =
                let build (a: int) =
                    let sb = System.Text.StringBuilder()
                    sb.Append "x"
                    sb.Length + a
            """);

        var removals = r.Catalog.Where(m => m.Category == "BlockRemoval").ToList();
        await Assert.That(removals.Select(m => m.MethodName).ToHashSet().SetEquals(["build"]))
            .IsTrue().Because(r.Dump());

        // The regression: before the `ignore` wrap, this file's non-unit head was an FS0001
        // the backstop could only answer by reverting the whole file.
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        object? Build(System.Reflection.Assembly asm) => Snippets.Call(asm, "Probe.NonUnit", "build", [5]);

        await Assert.That(Build(mutated)).IsEqualTo(Build(pristine)).Because(
            "baseline divergence — instrumentation changed inactive behaviour");

        using var _ = new Activation(removals.Single().Id);
        // With the Append removed the builder stays empty, so Length is 0 and only `a` remains.
        await Assert.That(Build(mutated)).IsEqualTo(5).Because(
            $"the non-unit statement removal never took effect:\n{r.Dump()}");
    }
    [Test]
    public async Task A_statement_followed_on_its_own_line_keeps_the_sequence_s_value()
    {
        // The schema is spelled `do (…)`, and `do` takes the rest of its line as its body. On
        // `(f.Invoke(); a + 1)` that made `do (…); a + 1` one `do`, so the sequence turned
        // `unit` with no mutant active: `lazy` built a `Lazy<unit>`, and a C# caller of the
        // member failed to compile against it. With the tail on the head's line the schema
        // goes without the `do`, so the removal is offered and the value stays.
        var r = Snippets.Rewrite("""
            namespace Probe

            module OneLine =
                let cached (f: System.Action) (a: int) = (lazy (f.Invoke(); a + 1)).Value
                let oneLine (f: System.Action) (a: int) = (f.Invoke(); a + 2)
                let split (f: System.Action) (a: int) =
                    f.Invoke()
                    a + 3
            """);

        var removals = r.Catalog.Where(m => m.Category == "BlockRemoval").Select(m => m.MethodName).ToHashSet();
        await Assert.That(removals.SetEquals(["cached", "oneLine", "split"])).IsTrue().Because(r.Dump());

        var mutated = r.LoadMutated();
        var noop = new Action(() =>
        {
        });
        await Assert.That(Snippets.Call(mutated, "Probe.OneLine", "cached", [noop, 1])).IsEqualTo(2).Because(r.Dump());
        await Assert.That(Snippets.Call(mutated, "Probe.OneLine", "oneLine", [noop, 1])).IsEqualTo(3).Because(r.Dump());
        await Assert.That(Snippets.Call(mutated, "Probe.OneLine", "split", [noop, 1])).IsEqualTo(4).Because(r.Dump());
    }
}
