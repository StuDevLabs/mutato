using System.Reflection;

namespace FscRewriter.Tests;

/// <summary>
/// The gated operators (#191) — the rows that clear both law-gates of
/// <c>docs/MUTATOR-RUBRIC.md</c> and fail a Stage-2 floor, so they ship behind a flag with
/// the floor named. Opt-in is the rubric's pressure-release valve, never a rejection.
/// <para>
/// Two claims are under test, and the first is the one that makes the second worth having:
/// <b>a gated row emits nothing at all when its flag is off</b>, and emits exactly its own
/// mutants when it is on. Every test here therefore runs the SAME snippet twice.
/// </para>
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class GatedTests
{
    private const string Rows = """
        namespace Probe

        open System

        module Gated =
            let verbs () : string list = [ "GET"; "HEAD"; "POST" ]
            let single () : int list = [ 7 ]
            let flags () : bool[] = [| true; false |]
            let clamp (x: int) : string = if x > 3 then "big" else "small"
            let orElse (o: int option) : int = Option.defaultValue 9 o
            let orArg (o: int option) : int = defaultArg o 9
            let blank (s: string) : bool = String.IsNullOrEmpty s
            let route (c: char) : int =
                match c with
                | 'i' -> 1
                | 's' -> 2
                | _ -> 0
        """;

    /// <summary>Every gated flag at once — the shape a `--collection-literals
    /// --force-conditionals …` run takes.</summary>
    private const string AllFlags =
        "collection-literals,pattern-constants,force-conditionals,option-defaults,blank-predicates";

    // Boundary-covering, as every tranche's grid is: `clamp` needs a value either side of 3
    // so both forced conditionals separate from each other, `orElse`/`orArg` need a `Some`
    // AND a `None` (the row is invisible on the defaulting path, which is its floor), and
    // `route` needs each mutable pattern constant plus one that falls through.
    private static List<(string Method, object?[] Args)> Grid() =>
    [
        ("verbs", []), ("single", []), ("flags", []),
        ("clamp", [1]), ("clamp", [3]), ("clamp", [4]),
        ("orElse", [FSharpOption<int>(5)]), ("orElse", [null]),
        ("orArg", [FSharpOption<int>(5)]), ("orArg", [null]),
        ("blank", [""]), ("blank", ["  "]), ("blank", ["x"]),
        ("route", ['i']), ("route", ['s']), ("route", ['z']),
    ];

    private static object? FSharpOption<T>(T value) =>
        typeof(Microsoft.FSharp.Core.FSharpOption<>).MakeGenericType(typeof(T))
            .GetMethod("Some", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [value]);

    private static object? Probe(Assembly asm, (string Method, object?[] Args) p)
    {
        try
        {
            var v = Snippets.Call(asm, "Probe.Gated", p.Method, p.Args);
            // A list/array result compares by reference otherwise, and every collection-literal
            // mutant would read as "never diverged".
            return v is System.Collections.IEnumerable e and not string
                ? string.Join("|", e.Cast<object?>())
                : v;
        }
        catch (TargetInvocationException e)
        {
            return "!" + e.InnerException!.GetType().Name;
        }
    }

    [Test]
    public async Task With_every_flag_off_no_gated_row_emits_anything()
    {
        var r = Snippets.Rewrite(Rows);
        var gated = r.Catalog
            .Where(
                m => m.Category is "CollectionLiteral" or "PatternConstant" or "ForcedConditional" or "OptionDefault")
            .ToList();

        await Assert.That(gated).IsEmpty().Because(
            $"a gated row emitted with no flag set — opt-in is the whole contract:\n{r.Dump()}");

        // Row 18 shares tranche 3's category, so its absence is checked by SYMBOL: nothing may
        // swap `IsNullOrEmpty`, while the default-on tranche-3 rows in the same file are
        // untouched by the gate.
        await Assert.That(r.Catalog.Any(m => m.To == "IsNullOrWhiteSpace")).IsFalse().Because(
            $"`--blank-predicates` is off:\n{r.Dump()}");
    }

    [Test]
    public async Task Every_gated_row_is_catalogued_inert_and_live_when_its_flag_is_on()
    {
        var r = Snippets.Rewrite(Rows, gatedOps: AllFlags);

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

        // Collection-literal element removal — one mutant per element, each the site's own
        // slice minus that element AND one separator, so the brackets and the spacing stand.
        // A single-element literal drops to the empty one, which unifies with the `else` arm.
        await Row("CollectionLiteral", "verbs",
            "[ \"HEAD\"; \"POST\" ]", "[ \"GET\"; \"POST\" ]", "[ \"GET\"; \"HEAD\" ]");
        await Row("CollectionLiteral", "single", "[  ]");
        await Row("CollectionLiteral", "flags", "[| false |]", "[| true |]");

        // Conditional forcing — two per predicate, which is half of why the floor is V.
        await Row("ForcedConditional", "clamp", "true", "false");

        // Fallback neutralisation, in both spellings. The replacement is the DEFAULT argument,
        // which sits on opposite sides of the two functions.
        await Row("OptionDefault", "orElse", "9");
        await Row("OptionDefault", "orArg", "9");

        // Row 18, handed over from tranche 3 (#190) — a static pair like `Math.Min ↔ Max`,
        // riding the same single-token emission path.
        await Row("StringMethod", "blank", "IsNullOrWhiteSpace");

        // Pattern constants. The Symbol column carries the CONSTANT, not the whole match, even
        // though the match is the site — which is what keeps the report readable.
        var pat = r.Catalog.Where(m => m.Category == "PatternConstant").Select(m => m.Op).ToHashSet();
        await Assert.That(pat.SetEquals(["'i'", "'s'"])).IsTrue().Because(
            $"pattern constants produced [{string.Join(", ", pat)}]:\n{r.Dump()}");

        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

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
    public async Task One_flag_turns_on_exactly_one_row()
    {
        // The mechanism's own test, and the reason the set is a CSV rather than a single
        // boolean: five rows share one env entry, and picking one must not drag in its
        // neighbours. A per-row bool that collapsed to "any gated row is on" would pass every
        // other test in this file.
        var r = Snippets.Rewrite(Rows, gatedOps: "force-conditionals");

        await Assert.That(r.Catalog.Any(m => m.Category == "ForcedConditional")).IsTrue().Because(r.Dump());
        await Assert.That(
                r.Catalog.Any(m => m.Category is "CollectionLiteral" or "PatternConstant" or "OptionDefault")).IsFalse()
            .Because($"one flag turned on more than its own row:\n{r.Dump()}");
        await Assert.That(r.Catalog.Any(m => m.To == "IsNullOrWhiteSpace")).IsFalse().Because(r.Dump());

        // An unknown name is inert rather than fatal — the CLI owns the flag vocabulary, and a
        // wrapper that threw on one would turn a stale config into a broken build.
        var junk = Snippets.Rewrite(Rows, gatedOps: "not-a-row");
        await Assert.That(
                junk.Catalog.Any(
                m => m.Category is "CollectionLiteral" or "PatternConstant" or "ForcedConditional" or "OptionDefault"))
            .IsFalse().Because(junk.Dump());
    }

    [Test]
    public async Task Option_defaults_covers_the_voption_spellings_too()
    {
        // #281's free rider. `ValueOption.defaultValue` and `defaultValueArg` are
        // `Option.defaultValue` and `defaultArg` over a struct option — same argument order,
        // same totality (each returns its default's own type, so the arm is type-identical to
        // the site) — so the row reaches them for two table entries. Fixtured rather than
        // asserted in the table, because the names and their argument ORDER are FSharp.Core's
        // to define and only a real compile proves them.
        const string src = """
            namespace Probe

            module VGated =
                let orElse (n: int) : int = ValueOption.defaultValue 9 (ValueSome n)
                let orArg (n: int) : int = defaultValueArg (ValueSome n) 9
            """;

        var off = Snippets.Rewrite(src);
        await Assert.That(off.Catalog.Any(m => m.Category == "OptionDefault")).IsFalse().Because(off.Dump());

        var r = Snippets.Rewrite(src, gatedOps: "option-defaults");
        var got = r.Catalog.Where(m => m.Category == "OptionDefault")
            .Select(m => $"{m.MethodName}: {m.To}").ToHashSet();
        await Assert.That(got.SetEquals(["orElse: 9", "orArg: 9"])).IsTrue().Because(
            $"produced [{string.Join(", ", got)}]:\n{r.Dump()}");
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        object? Probe(Assembly asm, string method) => Snippets.Call(asm, "Probe.VGated", method, [1]);

        foreach (var method in new[] { "orElse", "orArg" })
        {
            await Assert.That(Probe(mutated, method)).IsEqualTo(Probe(pristine, method)).Because(
                $"baseline divergence at {method}");
        }

        foreach (var m in r.Catalog.Where(m => m.Category == "OptionDefault"))
        {
            using var _ = new Activation(m.Id);
            await Assert.That(Probe(mutated, m.MethodName)).IsNotEqualTo(Probe(pristine, m.MethodName))
                .Because($"mutant #{m.Id} (`{m.Symbol}`) is dead:\n{r.Dump()}");
        }
    }

    [Test]
    public async Task A_comprehension_is_not_a_collection_literal()
    {
        // `[ a; b ]` and `[ for x in xs -> x ]` are the SAME AST node — an
        // `ArrayOrListComputed` wrapping one expression — so the row cannot key on the node.
        // Its parts are flattened and screened: a `for`/`yield`/`if`/`let` part means the
        // "elements" are control flow, and removing one is a different mutation under a
        // different law.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Comp =
                let plain : int list = [ 1; 2 ]
                let mapped (xs: int list) : int list = [ for x in xs -> x * 2 ]
                let yielded (xs: int list) : int list = [ for x in xs do yield x ]
                let conditional (b: bool) : int list = [ if b then 1 ]
            """, gatedOps: "collection-literals");

        var sites = r.Catalog.Where(m => m.Category == "CollectionLiteral").Select(m => m.MethodName).ToHashSet();
        await Assert.That(sites.SetEquals(["plain"])).IsTrue().Because(
            $"only the literal is a literal — got [{string.Join(", ", sites)}]:\n{r.Dump()}");
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task A_table_larger_than_the_data_table_boundary_is_declined_out_loud()
    {
        // The C# front-end's `DataTableMinElements` (8), carried across so both front-ends
        // draw the line in the same place. Above it, per-element mutants ARE the data-table
        // problem and the answer is the A3 collapse HOM, which this front-end does not have.
        //
        // For `--pattern-constants` the cap is doing a second job: the site of a pattern
        // mutation is the whole `match` (a schema is an expression and no pattern position
        // admits one), so an N-constant table emits N+1 copies of itself.
        //
        // Declined OUT LOUD — a silent cap reads as "covered everything" when it did not.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Big =
                let table : int list = [ 1; 2; 3; 4; 5; 6; 7; 8; 9 ]
                let dispatch (c: char) : int =
                    match c with
                    | 'a' -> 1
                    | 'b' -> 2
                    | 'c' -> 3
                    | 'd' -> 4
                    | 'e' -> 5
                    | 'f' -> 6
                    | 'g' -> 7
                    | 'h' -> 8
                    | 'i' -> 9
                    | _ -> 0
            """, gatedOps: "collection-literals,pattern-constants");

        await Assert.That(r.Catalog.Any(m => m.Category is "CollectionLiteral" or "PatternConstant")).IsFalse()
            .Because($"a 9-element table is past the boundary:\n{r.Dump()}");
        await Assert.That(r.Log.Count(l => l.Contains("declined a"))).IsEqualTo(2).Because(
            $"both declines must be logged, not silently dropped:\n{r.Dump()}");
    }

    [Test]
    public async Task A_bool_pattern_constant_is_never_collected()
    {
        // A bool pattern has exactly two constants, so negating one always produces a
        // duplicate or unreachable arm (FS0026) — a warning most of the time and a build break
        // under `--warnaserror`. Nothing is lost: the same mutation is row 2's wherever the
        // bool is an expression, and the `true` literal in `guard` below carries it.
        //
        // Numeric pattern constants are out for the other reason: they are numeric literals,
        // already dispositioned behind `--numeric-literals`, and collecting them here would
        // gate one row behind two flags.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Pats =
                let guard (b: bool) : int =
                    match b with
                    | true -> 1
                    | false -> 0
                let numeric (n: int) : int =
                    match n with
                    | 1 -> 10
                    | _ -> 0
                let nested (x: char option) : int =
                    match x with
                    | Some 'q' -> 1
                    | _ -> 0
            """, gatedOps: "pattern-constants");

        var got = r.Catalog.Where(m => m.Category == "PatternConstant").Select(m => m.Op).ToHashSet();
        await Assert.That(got.SetEquals(["'q'"])).IsTrue().Because(
            $"only the char constant is collectable — got [{string.Join(", ", got)}]:\n{r.Dump()}");
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task Every_element_shape_a_literal_can_hold_still_collects()
    {
        // The other half of the comprehension screen. It is an ALLOW-list of `SynExpr` case
        // names, so its failure direction is the cheap one — an unrecognised shape screens the
        // literal out rather than removing a `for` — but the cost of that direction is SILENT
        // lost mutants, so the shapes real code actually puts in a literal are pinned here.
        // One binding per shape: a miss names itself instead of collapsing a whole set.
        var r = Snippets.Rewrite("""
            namespace Probe

            open System

            type Point = { X: int; Y: int }

            module Shapes =
                let idents (a: int) (b: int) : int list = [ a; b ]
                let apps (f: int -> int) : int list = [ f 1; f 2 ]
                let tuples : (int * int) list = [ (1, 2); (3, 4) ]
                let records : Point list = [ { X = 1; Y = 2 }; { X = 3; Y = 4 } ]
                let lambdas : (int -> int) list = [ (fun x -> x); (fun x -> x + 1) ]
                let interps (n: int) : string list = [ $"a{n}"; $"b{n}" ]
                let ctors : Uri list = [ Uri("http://a/"); Uri("http://b/") ]
                let props : string list = [ String.Empty; Environment.NewLine ]
                let boxed : obj list = [ box 1; (2 :> obj) ]
                let ranged : int list = [ 1 .. 3 ]
            """, gatedOps: "collection-literals");

        string[] shapes = [
            "idents",
            "apps",
            "tuples",
            "records",
            "lambdas",
            "interps",
            "ctors",
            "props",
            "boxed",
            "ranged"
        ];
        var sites = r.Catalog.Where(m => m.Category == "CollectionLiteral").Select(m => m.MethodName).ToHashSet();
        await Assert.That(sites.SetEquals(shapes)).IsTrue().Because(
            $"a literal shape stopped being one — missing [{string.Join(", ", shapes.Except(sites))}]:\n{r.Dump()}");
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }
}
