namespace FscRewriter.Tests;

/// <summary>
/// Shapes whose mutants used to reach recovery as compile errors, each from a field report's own snippet. Recovery
/// drops such an arm, and the arms the error took with it, so each one cost valid mutants; a generic value cost a
/// bisect per value and, past the budget, the whole file. Each is now either spelled so it compiles or not collected.
/// </summary>
public class RecoveryShapesTests
{
    [Test]
    public async Task A_statement_with_its_tail_on_the_same_line_keeps_the_tail_s_type()
    {
        // `do (…) ; true` reads as `do ((…) ; true)`: the `do` took the tail, the sequence became `unit`, and the
        // `with _ -> false` beside it went down too. Inside a computation expression the bare `(…)` is FS0792, so the
        // row skips `inCe`.
        var r = Snippets.Rewrite("""
            module Probe.OneLine

            let tryAdd (add: int -> unit) (n: int) =
                try add n ; true
                with _ -> false

            let addAll (add: int -> unit) (n: int) =
                match n with
                | 0 -> false
                | _ -> add n ; true

            let inCe (add: int -> unit) (n: int) = async { add n ; return 1 }
            """);

        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.Category == "BlockRemoval").Select(m => m.MethodName).Order())
            .IsEquivalentTo(["addAll", "tryAdd"]).Because(r.Dump());
        // tryAdd: the removal and both literals; addAll: the removal and both literals.
        await Assert.That(r.Catalog.Count(m => m.MethodName is "tryAdd" or "addAll")).IsEqualTo(6).Because(r.Dump());

        var calls = new List<int>();
        var add = Microsoft.FSharp.Core.FuncConvert.FromAction<int>(calls.Add);
        var mutated = r.LoadMutated();
        await Assert.That((bool?)Snippets.Call(mutated, "Probe.OneLine", "tryAdd", [add, 1])).IsTrue();
        await Assert.That(calls).IsEquivalentTo([1]);

        var removal = r.Catalog.Single(m => m is { Category: "BlockRemoval", MethodName: "tryAdd" });
        using (new Activation(removal.Id))
        {
            // Removed, the call is gone and the tail still answers.
            await Assert.That((bool?)Snippets.Call(mutated, "Probe.OneLine", "tryAdd", [add, 2])).IsTrue();
        }

        await Assert.That(calls).IsEquivalentTo([1]);
    }

    [Test]
    public async Task A_custom_operation_in_any_builder_is_not_a_removable_statement()
    {
        // `require … "…"` is the builder's own operation, which `do (if … else ignore (require …))` is not (FS3095).
        // Row 14 leaves a non-unit line of any builder but async/task alone (it may be a yield, or an operation).
        // Its arguments keep their mutants.
        var r = Snippets.Collect("""
            module Probe.CustomOps

            type CheckBuilder() =
                member _.Yield(()) : string list = []
                [<CustomOperation("require")>]
                member _.Require(errors: string list, ok: bool, message: string) =
                    if ok then errors else message :: errors

            let check = CheckBuilder()

            let validate (age: int) (name: string) =
                check {
                    require (age > 17) "too young"
                    require (name <> "") "no name"
                }

            let logged (log: string -> unit) =
                async {
                    log "first"
                    return 1
                }
            """);

        await Assert.That(r.Catalog.Any(m => m is { MethodName: "validate", Category: "BlockRemoval" }))
            .IsFalse().Because(r.Dump());
        await Assert.That(r.Catalog.Count(m => m.MethodName == "validate")).IsEqualTo(5).Because(r.Dump());
        // A builder that declares no custom operation keeps the row.
        await Assert.That(r.Catalog.Any(m => m is { MethodName: "logged", Category: "BlockRemoval" }))
            .IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task A_format_chosen_by_a_match_is_a_format()
    {
        var r = Snippets.Collect("""
            module Probe.Formats

            let format (digits: int) (value: float) =
                sprintf (match digits with
                         | 2 -> "%.2f"
                         | _ -> "%.0f") value

            let pick (b: bool) = sprintf (if b then "%d!" else "%d?") 1
            """);

        await Assert.That(r.Catalog.Any(m => m.Category == "String")).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task A_generic_module_value_takes_no_schema_outside_its_lambdas()
    {
        // Any `if` in `constant`'s right-hand side makes it ungeneralizable: FS0030 at its name, in no arm's range.
        // `config` has no type variable to lose, `routed` is a call and never generalized, and the lambda's body is a
        // function's body: all three keep their mutants.
        var r = Snippets.Rewrite("""
            module Probe.Generic

            type Mapping<'a> = { Name: string; Read: 'a -> int }

            type Config = { Host: string; Port: int }

            let constant = { Name = "constant"; Read = fun _ -> 6 * 7 }

            let config = { Host = "localhost"; Port = 80 }

            let route (path: string) (handler: int -> int) = path, handler

            let routed = route "/home" (fun x -> x)
            """);

        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
        await Assert.That(r.Catalog.Select(m => m.Symbol).Order()).IsEquivalentTo(
            ["\"/home\"  ->  \"\"", "\"localhost\"  ->  \"\"", "*  ->  /"]).Because(r.Dump());
    }
}
