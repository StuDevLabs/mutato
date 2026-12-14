namespace FscRewriter.Tests;

/// <summary>
/// Tranche 2 of <c>docs/ROADMAP-MUTATORS-FSHARP.md</c>, rows 12 and 13 — the two
/// operand-swap rows: composition-operand swap (<c>f &gt;&gt; g</c> → <c>g &gt;&gt; f</c>) and
/// same-type argument swap. Both are whole-span rows that re-spell a slice rather than
/// replace it, so both inherit tranche 1's phantom trap and tranche 2's type-identity law —
/// and both add one of their own, the pinned-result-type guard.
/// </summary>
public class Tranche2bTests
{
    private const string Rows = """
        namespace Probe

        type Pair = Pair of string * string

        module T2b =
            let inc (x: int) : int = x + 1
            let dbl (x: int) : int = x * 2
            let both (x: int) : int = (inc >> dbl) x
            let mapped (a: int[]) = Array.map (inc >> dbl) a
            let (>=>) (f: int -> int) (g: int -> int) : int -> int = fun x -> g (f x)
            let kleisli (x: int) : int = (inc >=> dbl) x
            let normalised (s: string) : string = s.Replace('/', '_')
            let sliced (s: string) : string = s.Substring(1, 3)
            let paired (n: int) : string =
                match Pair("a", "b") with
                | Pair(x, y) -> if n > 0 then x else y
        """;

    private static List<(string Method, object?[] Args)> Grid() =>
    [
        ("both", [3]),
        ("mapped", [new[] { 3, 4 }]),
        ("kleisli", [3]),
        ("normalised", ["a/b"]),
        ("sliced", ["abcdef"]),
        ("paired", [1]),
        ("paired", [0]),
    ];

    [Test]
    public async Task Both_operand_swap_rows_are_catalogued_inert_and_live()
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

        // Row 12 — the whole site is re-spelled with its operands exchanged, and everything
        // between them (the operator token and its spacing) is kept verbatim. Both the
        // FSharp.Core operators and the user-defined Kleisli spelling, which is the half of
        // the row a mangled-name table would miss.
        await Row("Composition", "both", "dbl >> inc");
        await Row("Composition", "mapped", "dbl >> inc");
        await Row("Composition", "kleisli", "dbl >=> inc");

        // Row 13 — the site is the WHOLE call, not the argument list: F# takes a .NET
        // method's arguments syntactically, so an `if` wrapped around `(a, b)` would be a
        // one-argument call to a three-argument method. One arm per admissible adjacent pair,
        // and admissible means same-class literals — see the blind-swap fixture below.
        await Row("Argument", "normalised", "s.Replace('_', '/')");
        await Row("Argument", "sliced", "s.Substring(3, 1)");
        await Row("Argument", "paired", "Pair(\"b\", \"a\")");

        // Nothing reached the backstop. Both rows are type-total on what they admit, and a
        // drop here would mean the emitter is guessing where it should not.
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        object? Probe(System.Reflection.Assembly asm, (string Method, object?[] Args) p) =>
            Snippets.Call(asm, "Probe.T2b", p.Method, p.Args);

        static object? Norm(object? v) => v is int[] a ? string.Join(",", a) : v;

        foreach (var p in Grid())
        {
            await Assert.That(Norm(Probe(mutated, p))).IsEqualTo(Norm(Probe(pristine, p))).Because(
                $"baseline divergence at {p.Method} — instrumentation changed inactive behaviour");
        }

        foreach (var m in r.Catalog)
        {
            using var _ = new Activation(m.Id);
            var flipped = Grid().Any(p => !Equals(Norm(Probe(mutated, p)), Norm(Probe(pristine, p))));
            await Assert.That(flipped).IsTrue().Because(
                $"mutant #{m.Id} (`{m.Symbol}` at {m.StartLine},{m.StartColumn}) never diverged — catalogued but dead:\n{r.Dump()}");
        }
    }

    [Test]
    public async Task The_pinned_result_type_guard_keeps_a_swap_out_of_an_unannotated_signature()
    {
        // The one shape neither the parse gate nor the backstop can clean up after. A swap in
        // RESULT position of an unannotated binding type-checks perfectly well and silently
        // REGENERALISES the binding — `compose` goes from
        // `('a -> 'b) -> ('b -> 'c) -> ('a -> 'c)` to `('a -> 'a) -> ('a -> 'a) -> ('a -> 'a)`
        // — so the compiler blames the first call site that used it polymorphically, which is
        // in no mutant's span and may be in another file entirely. The backstop answers that
        // by reverting an innocent file, or by bailing the whole project to pass-through.
        //
        // Measured with the guard removed, on this exact snippet: `error FS0001: Type
        // mismatch` at (9,40) — the `textual` CALL SITE, two lines below the swap — followed
        // by `backstop reverted whole file` and `all 4 candidates dropped, pass-through`.
        // Every other mutant in the file went with it. That is what the two assertions below
        // pin: no Composition mutant in `compose`, and the file still carrying its other rows.
        // Spelled with a generic Kleisli operator: `>>` swaps only between operands shown to be
        // `A -> A` (OperandScreenTests), and this guard is what the Kleisli spellings keep.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Guarded =
                let (>=>) f g = fun x -> g (f x)
                let inc (x: int) = x + 1
                let dbl (x: int) = x * 2
                let show (x: int) = string x
                let compose f g = f >=> g
                let numeric (n: int) = compose inc dbl n
                let textual (n: int) = compose inc show n
                let pinned: int -> int = inc >=> dbl
            """);

        var composed = r.Catalog.Where(m => m.Category == "Composition").Select(m => m.MethodName).ToHashSet();
        await Assert.That(composed.SetEquals(["pinned"])).IsTrue().Because(
            $"only the annotated binding may carry a composition swap:\n{r.Dump()}");

        // The file was not reverted — the guard ran at COLLECTION, so the arithmetic and
        // literal rows beside it survived. Without it this set is empty.
        await Assert.That(r.Catalog.Any(m => m.Category == "Arithmetic")).IsTrue().Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task The_pinned_guard_reaches_a_chains_inner_link_and_a_computation_expression_return()
    {
        // Two positions a single-App pinned guard would miss, each escaping the same way
        // `compose` does. A nested composition — `f >> g >> h` is `(f >> g) >> h` — flows into
        // the binding's inferred signature through EVERY `>>`, not just the outermost; screening
        // only the outer App left the inner `f >> g` collectable and emitted. A computation
        // expression is `App(builder, ComputationExpr(body))`, and the body's `return`/`yield`
        // value determines the builder's type argument, so a swap there escapes through the
        // binding just the same. Both are asserted as absences: the annotated bindings beside
        // them (`pinnedChain`, `pinnedCe`) still carry every link, which is what pins that the
        // screen is the unannotated-result-position rule and not a blanket "no composition here".
        // A generic Kleisli operator, like the test above.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Escapes =
                let (>=>) f g = fun x -> g (f x)
                let inc (x: int) = x + 1
                let dbl (x: int) = x * 2
                let sq (x: int) = x * x
                let compose3 f g h = f >=> g >=> h
                let pinnedChain: int -> int = inc >=> dbl >=> sq
                let built () = async { return inc >=> dbl }
                let pinnedCe: int -> int = inc >=> dbl
            """);

        var composed = r.Catalog.Where(m => m.Category == "Composition").Select(m => m.MethodName).ToHashSet();
        await Assert.That(composed.SetEquals(["pinnedChain", "pinnedCe"])).IsTrue().Because(
            $"a swap in result position of an unannotated binding must be screened whether it is a\n" +
            $"chain's inner link or a computation-expression return:\n{r.Dump()}");

        // The two annotated bindings carry a swap per link — three in all (two for the chain,
        // one for `pinnedCe`) — so the screen removed the unannotated ones without silencing the
        // whole row, and nothing reached the backstop.
        await Assert.That(r.Catalog.Count(m => m.Category == "Composition")).IsEqualTo(3).Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task A_named_argument_is_never_dragged_into_a_swap()
    {
        // A named argument is ORDER-INSENSITIVE by language rule, so a swap that moves one is
        // an equivalent mutant by construction. The screen is per PAIR rather than per
        // argument list: `Compare("a", "b", ignoreCase = true)` keeps the one real swap it
        // has and never touches the named slot. The same shape is screened one level down, where
        // the `=` itself is not an equality test.
        var r = Snippets.Collect("""
            namespace Probe

            module Named =
                let cmp () : int = System.String.Compare("a", "b", ignoreCase = true)
            """);

        var swapped = r.Catalog.Where(m => m.Category == "Argument").Select(m => m.To).ToHashSet();
        await Assert.That(swapped.SetEquals(["System.String.Compare(\"b\", \"a\", ignoreCase = true)"]))
            .IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task Diagnostic_call_arguments_are_not_swapped()
    {
        // The M5 carve-out registry's third consumer. `ArgumentException(message, paramName)`
        // is two same-class literals and so passes row 13's admission test on shape alone —
        // and exchanging them rearranges text no assertion inspects, manufacturing a survivor
        // per site. `new T(…)` is its own AST node rather than an application, so the callee
        // name has to be read from the constructed TYPE as well as from an application head.
        var r = Snippets.Collect("""
            namespace Probe

            module Diag =
                let checked' (n: int) : int =
                    if n < 0 then raise (System.ArgumentException("must not be negative", "n"))
                    if n > 99 then raise (new System.ArgumentOutOfRangeException("n", "too large"))
                    n
                let joined (n: int) : string = System.String.Concat("x", "y")
            """);

        var swapped = r.Catalog.Where(m => m.Category == "Argument").Select(m => m.MethodName).ToHashSet();
        await Assert.That(swapped.SetEquals(["joined"])).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task Blind_argument_swaps_are_not_emitted()
    {
        // Row 13 was scoped to emit on ANY adjacent pair and let the backstop reject the
        // mismatches, on M4's finding that a type-invalid swap is blamed on the mutated line.
        // That finding was measured on composition swaps and does not carry here: a
        // composition swap mis-types the site, an argument swap mis-types what the site
        // PRODUCES, and F# blames the consumer.
        //
        // A web router's routing table, reduced. The swap fixes the type arguments of a
        // `Dictionary<_, _>` declared on the line above, so blind it compiles to an error on the
        // LOOKUP below — inside no mutant's span, so the backstop can only revert the whole
        // file, a net loss. An exact same-type test needs the typed tier (M6c).
        var r = Snippets.Rewrite("""
            namespace Probe

            open System.Collections.Generic

            module Blind =
                let lookup (pairs: (int * string) list) (key: int) : string =
                    let map = Dictionary<_, _>(List.length pairs)
                    pairs |> List.iter (fun (p, h) -> map.Add(p, h))
                    match map.TryGetValue key with
                    | true, v -> v
                    | false, _ -> ""
            """);

        await Assert.That(r.Catalog.Any(m => m.Category == "Argument")).IsFalse().Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }
}
