namespace FscRewriter.Tests;

/// <summary>
/// Corpus tests for the rewrite decisions themselves: which sites become candidates,
/// how they are attributed (DeclaringType/MethodName — what the catalog, the --filter
/// and the report key on), which are deliberately carved out, and what the backstop
/// drops. Every snippet's mutated output is emitted by the real fsc, so "the catalog
/// says X" always implies "and it compiles".
/// </summary>
public class RewriteTests
{
    [Test]
    public async Task Tranche1_operator_families_are_all_covered()
    {
        var r = Snippets.Rewrite("""
            namespace Probe

            module Ops =
                let arith (a: int) (b: int) = (a + b) - (a * b) / 1 + (a % 2)
                let compare (a: int) (b: int) = (a < b, a <= b, a > b, a >= b, a = b, a <> b)
                let logic (a: bool) (b: bool) = (a && b) || (a && not b)
            """);
        var pairs = r.Catalog.Select(m => (m.Op, m.To)).ToHashSet();
        (string, string)[] expected =
            [("+", "-"), ("-", "+"), ("*", "/"), ("/", "*"), ("%", "*"),
             ("<", ">="), ("<=", ">"), (">", "<="), (">=", "<"), ("=", "<>"), ("<>", "="),
             ("&&", "||"), ("||", "&&")];
        foreach (var e in expected)
        {
            await Assert.That(pairs.Contains(e)).IsTrue().Because($"missing {e}:\n{r.Dump()}");
        }

        var categories = r.Catalog.Select(m => m.Category).ToHashSet();
        foreach (var c in (string[])["Arithmetic", "Comparison", "Equality", "Logical"])
        {
            await Assert.That(categories.Contains(c)).IsTrue().Because(r.Dump());
        }
    }

    [Test]
    public async Task Each_site_emits_its_whole_replacement_set()
    {
        // M2: a site is spliced ONCE and dispatched by a Sel-chain with one arm per
        // replacement, so the catalog carries one row per (site, replacement) — sharing a
        // span, differing in Symbol/Replacement, each with its own id. Comparisons carry
        // {boundary shift, negation}; the single-replacement families stay at one. The
        // direction flip M2 shipped as a third arm was retired by #198 — with all three
        // emitted the negation's kill-set is the union of its siblings' — so this also
        // pins the F# set to the C# engine's (`Support.cs:601-604`) and to Stryker's.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Sets =
                let lt (a: int) (b: int) = a < b
                let ge (a: int) (b: int) = a >= b
                let eq (a: int) (b: int) = a = b
                let add (a: int) (b: int) = a + b
            """);

        var lt = r.Catalog.Where(m => m.MethodName == "lt").ToList();
        await Assert.That(lt.Select(m => m.To).ToHashSet().SetEquals(["<=", ">="])).IsTrue().Because(r.Dump());
        var ge = r.Catalog.Where(m => m.MethodName == "ge").ToList();
        await Assert.That(ge.Select(m => m.To).ToHashSet().SetEquals([">", "<"])).IsTrue().Because(r.Dump());
        await Assert.That(r.Catalog.Count(m => m.MethodName == "eq")).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog.Count(m => m.MethodName == "add")).IsEqualTo(1).Because(r.Dump());

        // The set shares one site: same span, distinct ids, and each arm's Replacement is
        // the original slice carrying that arm's operator.
        await Assert.That(lt.Select(m => (m.StartLine, m.StartColumn, m.EndLine, m.EndColumn)).Distinct().Count())
            .IsEqualTo(1).Because($"the set must be attributed to ONE site:\n{r.Dump()}");
        await Assert.That(lt.Select(m => m.Id).Distinct().Count()).IsEqualTo(2).Because(
            $"a shared id would leave the siblings looking uncovered:\n{r.Dump()}");
        foreach (var m in lt)
        {
            await Assert.That(m.Replacement).IsEqualTo($"a {m.To} b").Because(r.Dump());
        }
    }

    [Test]
    public async Task Catalog_attribution_names_the_declaring_scope_and_binding()
    {
        var r = Snippets.Rewrite("""
            namespace Probe

            module Outer =
                let topAdd (a: int) (b: int) = a + b

                module Inner =
                    let nested (x: int) = x * 2

            type Machine(seed: int) =
                member _.Step (n: int) = seed + n
            """);
        var top = r.Catalog.Single(m => m.MethodName == "topAdd");
        await Assert.That(top.DeclaringType).IsEqualTo("Probe.Outer").Because(r.Dump());
        var nested = r.Catalog.Single(m => m.MethodName == "nested");
        await Assert.That(nested.DeclaringType).IsEqualTo("Probe.Outer.Inner").Because(r.Dump());
        var member_ = r.Catalog.Single(m => m.MethodName == "Step");
        await Assert.That(member_.DeclaringType).IsEqualTo("Probe.Machine").Because(r.Dump());
    }

    [Test]
    public async Task Type_filter_scopes_the_rewrite()
    {
        const string Source = """
            namespace Probe

            module Keep =
                let f (a: int) (b: int) = a + b

            module Drop =
                let g (a: int) (b: int) = a - b
            """;
        var r = Snippets.Rewrite(Source, typeFilter: "Probe.Keep");
        await Assert.That(r.Catalog.Count).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog[0].DeclaringType).IsEqualTo("Probe.Keep").Because(r.Dump());
    }

    [Test]
    public async Task Inline_bodies_are_carved_out()
    {
        // Inline bodies are compiled into CONSUMER assemblies, where the internal
        // injected runtime is unreachable — mutating them would break downstream
        // compiles (the FsToolkit finding: 390 inline fns, carve-out is load-bearing).
        var r = Snippets.Rewrite("""
            namespace Probe

            module Inl =
                let inline addInline a b = a + b
                let addPlain (a: int) (b: int) = a + b
            """);
        await Assert.That(r.Catalog.Count).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog[0].MethodName).IsEqualTo("addPlain").Because(r.Dump());
    }

    [Test]
    public async Task Quotation_bodies_are_carved_out()
    {
        // Quotation consumers analyze the captured tree; a schemata inside one changes
        // observed structure even when dormant — the F# analogue of C# expression trees.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Q =
                let quoted () = <@ 1 + 2 @>
                let plain (a: int) (b: int) = a + b
            """);
        await Assert.That(r.Catalog.Count).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog[0].MethodName).IsEqualTo("plain").Because(r.Dump());
    }

    [Test]
    public async Task Literal_bindings_are_carved_out()
    {
        // [<Literal>] initializers must stay compile-time constants; a schemata there is
        // a guaranteed compile error, so the walker skips rather than leaning on the
        // backstop.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Lit =
                [<Literal>]
                let Answer = 40 + 2
                let plain (a: int) (b: int) = a + b
            """);
        await Assert.That(r.Catalog.Count).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog[0].MethodName).IsEqualTo("plain").Because(r.Dump());
    }

    [Test]
    public async Task String_concat_plus_is_screened_syntactically()
    {
        var r = Snippets.Rewrite("""
            namespace Probe

            module S =
                let greet (name: string) = "hi " + name
                let count (a: int) (b: int) = a + b
            """);
        // The `+` swap is emitted for `count` and refused for `greet` — `"hi " - name`
        // has no meaning. The literal in `greet` is a String site, not an Arithmetic one,
        // so it is scoped out of this assertion rather than absent from the catalog.
        var arith = r.Catalog.Where(m => m.Category == "Arithmetic").ToList();
        await Assert.That(arith.Count).IsEqualTo(1).Because(r.Dump());
        await Assert.That(arith[0].MethodName).IsEqualTo("count").Because(r.Dump());
    }

    [Test]
    public async Task Named_arguments_and_property_setters_are_not_equality()
    {
        // Regression, Giraffe M5: F# spells three things `=` and the untyped AST reports
        // all three as `App(op_Equality, …)`. Mutating a named argument or an object
        // initialiser's property setter emits something that is not F#, and because the
        // unit of failure here is the whole-FILE revert, ONE such site cost four Giraffe
        // files 45 mutants between them. The log assertion is the real one: without the
        // screen this snippet reverts entirely and the catalog is empty.
        var r = Snippets.Rewrite("""
            namespace Probe

            type Settings() =
                member val Indent = false with get, set
                member val Depth = 0 with get, set

            type Reader(text: string) =
                member val Text = text with get, set
                member val Trim = false with get, set

            type Binder() =
                member _.Bind(?culture: int, ?depth: int) = defaultArg culture 0 + defaultArg depth 0
                member _.Named(first: int, second: int) = first - second

            module Calls =
                let init () = Settings(Indent = true, Depth = 1)
                let initOne () = Settings(Indent = true)
                let spaced () = Settings (Indent = true)
                let newed () = new Settings(Indent = true, Depth = 2)
                let newedMultiline () =
                    new Reader(
                        "body",
                        Trim = true
                    )
                let optional (b: Binder) (culture: int option) = b.Bind(?culture = culture)
                let named (b: Binder) = b.Named(first = 1, second = 2)
                let same (a: int) (b: int) = a = b
            """);

        var eq = r.Catalog.Where(m => m.Category == "Equality").ToList();
        await Assert.That(eq.Select(m => m.MethodName).ToList()).IsEquivalentTo(["same"]).Because(
            $"only the real `a = b` may become an Equality mutant:\n{r.Dump()}");
        await Assert.That(eq[0].Op).IsEqualTo("=").Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(
            $"a screened `=` must never reach the parse gate or the backstop:\n{r.Dump()}");
    }

    [Test]
    public async Task Equality_in_ordinary_argument_position_survives_the_screen()
    {
        // The other side of the same screen, and the reason it can't just be "any `=`
        // inside a call": `f (a = b)` where `f` takes a bool IS a real equality. It is
        // told apart from a setter by the head — an ordinary lowercase function applied
        // with a space is neither method-ish nor PascalCase-LHS — and a DU case
        // constructor like `Some` reads the same way.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Args =
                let takesBool (flag: bool) = if flag then 1 else 0
                let passed (a: int) (b: int) = takesBool (a = b)
                let wrapped (a: int) (b: int) = Some (a = b)
            """);

        var eq = r.Catalog.Where(m => m.Category == "Equality").ToList();
        await Assert.That(eq.Select(m => m.MethodName).OrderBy(n => n).ToList())
            .IsEquivalentTo(["passed", "wrapped"]).Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task Backstop_drops_only_the_uncompilable_mutant()
    {
        // `+` on a custom type with no `-` defined: the swap is a type error the
        // syntactic screens can't see. The type gate must drop exactly that mutant —
        // the int-typed `+` inside the operator's own body stays and compiles.
        // Which gate answers is #240's business and not this fixture's: the front-run
        // takes it in-process, and with `MUTATO_FSHARP_NO_FRONTRUN=1` the fsc probe does.
        var r = Snippets.Rewrite("""
            namespace Probe

            type V =
                | V of int

                static member (+) (V a, V b) = V (a + b)

            module VOps =
                let combine (a: V) (b: V) = a + b
            """);
        await Assert.That(r.Log.Any(l => l.Contains("dropped mutant"))).IsTrue().Because(
            $"expected a type-gate drop for combine's `+` on V:\n{r.Dump()}");
        await Assert.That(r.Catalog.Count).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog[0].DeclaringType).IsEqualTo("Probe.V").Because(
            $"the survivor must be the int `+` inside the (+) member, not combine's:\n{r.Dump()}");
    }

    [Test]
    public async Task Comparison_sets_add_no_backstop_pressure()
    {
        // The relational set is free at the backstop, and the reason is a
        // language law rather than luck: `<`, `<=`, `>` and `>=` all resolve through the
        // same `comparison` constraint (F# does NOT do per-operator member lookup for
        // them — a class defining only `op_LessThan` fails on `<` itself), so if the
        // ORIGINAL site compiles, every sibling does. Contrast `+` -> `-` above, which IS
        // a per-operator lookup and does drop. Custom DU with structural comparison —
        // where a type-driven drop would show up if one existed.
        var r = Snippets.Rewrite("""
            namespace Probe

            type Version =
                | Version of int * int

            module Cmp =
                let older (a: Version) (b: Version) = a < b
                let atLeast (a: Version) (b: Version) = a >= b
            """);
        await Assert.That(r.Log.Any(l => l.Contains("backstop dropped"))).IsFalse().Because(r.Dump());
        await Assert.That(r.Catalog.Count).IsEqualTo(4).Because(
            $"both sites must keep both relational siblings:\n{r.Dump()}");
    }

    [Test]
    public async Task Lambda_bodies_yield_one_candidate_per_site()
    {
        // Regression, Giraffe 2026-08-03: SynExpr.Lambda keeps `parsedData` (the
        // pre-desugaring copy of args + body) beside the desugared body, so a generic
        // field walk collected every in-lambda expression TWICE. The duplicate shares the
        // original's span, nests as its child, and the outer copy then renders unmutated
        // source — a catalogued mutant nothing can kill. 8 of Giraffe's 79 sites, all
        // inside lambdas, and each phantom landed in the survivor column.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Lam =
                let bumped (xs: int list) = xs |> List.map (fun x -> x + 1)
                let picked (xs: int list) = xs |> List.filter (fun x -> x > 0 && x < 10)
                let curried = fun (a: int) (b: int) -> a + b * 2
                let destructured = fun (a: int, b: int) -> a - b
            """);

        // The site key is the WHOLE span, not its start: `x > 0 && x < 10` gives the `&&`
        // and the `>` the same start offset and only the end separates them.
        var sites = r.Catalog.Select(m => (m.StartLine, m.StartColumn, m.EndLine, m.EndColumn)).ToList();
        await Assert.That(sites.Zip(r.Catalog, (s, m) => (s, m.Symbol)).Distinct().Count()).IsEqualTo(r.Catalog.Count)
            .Because($"a span produced two identical candidates — the outer one is an unkillable phantom:\n{r.Dump()}");
        // Sites: +, >, &&, <, +, *, -, and `picked`'s whole `xs |> List.filter …` pipe
        // (tranche 2's row 11) — eight, none doubled. `&&`'s two operand forcings (row 5)
        // reuse the two comparison spans exactly, so the span count is unchanged and only
        // the Symbol separates them — which is what the assertion above checks.
        // Mutants: twelve, because the two comparisons each carry the {shift, negation}
        // relational set (M2, narrowed by #198) and each is also forced to `true` once.
        await Assert.That(sites.Distinct().Count()).IsEqualTo(8).Because(r.Dump());
        await Assert.That(r.Catalog.Count).IsEqualTo(12).Because(r.Dump());
    }

    [Test]
    public async Task Multi_line_strings_and_directives_are_screened_not_broken()
    {
        // What survives M3's retirement of the collapse screen: the two shapes a
        // constant rightward indent genuinely cannot serve. `banner`'s slice overlaps a
        // triple-quoted literal, where padding lands INSIDE the value — invisible to the
        // compiler and to the parse gate, and wrong in the dormant `else` arm as much as
        // in the mutated ones. `toggled`'s slice carries a line-anchored `#if`. Both are
        // screened at collection; everything else still compiles and mutates. Interior
        // comments, `->`, `let`, `match` and `[` are NOT on this list any more — see
        // LayoutTests.
        var r = Snippets.Rewrite(""""
            namespace Probe

            module Screen =
                let banner (n: int) =
                    """line one
            line two""".Length + n

                let toggled (n: int) =
                    n +
            #if DEBUG
                        1
            #else
                        2
            #endif

                let plain (a: int) (b: int) = a + b
            """");
        await Assert.That(r.Catalog.Any(m => m.MethodName == "banner")).IsFalse().Because(
            $"a slice overlapping a multi-line string literal must be screened out:\n{r.Dump()}");
        await Assert.That(r.Catalog.Any(m => m.MethodName == "toggled")).IsFalse().Because(
            $"a slice carrying a line-leading # directive must be screened out:\n{r.Dump()}");
        await Assert.That(r.Catalog.Any(m => m.MethodName == "plain")).IsTrue().Because(r.Dump());
        // Screened at collection, not dropped downstream: a gate hit here would mean the
        // screen missed and the mutated source was actually broken.
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    /// <summary>MUTATO_FSHARP_TYPES is process-global, so the tier's on/off tests share a lane.</summary>
    private const string TypedTierGroup = "mutato-typed-tier";

    [Test]
    [NotInParallel(TypedTierGroup)]
    public async Task String_typed_variables_are_screened_when_the_typed_tier_is_opted_into()
    {
        var prior = Environment.GetEnvironmentVariable("MUTATO_FSHARP_TYPES");
        Environment.SetEnvironmentVariable("MUTATO_FSHARP_TYPES", "1");
        try
        {
            // M6a (#211). `+` on two string-typed VARIABLES is the shape the syntactic screen
            // cannot see — `isStringish` only ever knew literals — so it was emitted, rejected
            // by fsc, and dropped. That cost 8 of Giraffe's own drops and, because the unit of
            // failure is the whole-file revert, put every mutant sharing those files at risk.
            // The typed index answers it exactly.
            // joinProps / joinQuals make the QUALIFIED expression the only string operand on
            // each side, so no plain string Ident can screen the `+` for them — they screen
            // only if the DotGet/LongIdent lookup itself resolves. FCS reports a qualified
            // value/member use at the whole expression's start (the receiver), which is exactly
            // `e.Range`; this guards against re-keying isStringish off the trailing identifier,
            // which silently misses both.
            var r = Snippets.Rewrite("""
            namespace Probe

            module Consts =
                let greetingA = "hi"
                let greetingB = "yo"

            type Holder(v: string) =
                member _.Value = v

            module Typed =
                let joinVars (a: string) (b: string) = a + b
                let joinChar (c: char) (s: string) = string c + s
                let joinProps (h: Holder) (h2: Holder) = h.Value + h2.Value
                let joinQuals () = Consts.greetingA + Consts.greetingB
                let addInts (a: int) (b: int) = a + b
            """);

            // Scoped to Arithmetic: the String-literal operator has its own sites here.
            var arith = r.Catalog.Where(m => m.Category == "Arithmetic").ToList();
            await Assert.That(arith.Select(m => m.MethodName).ToHashSet().SetEquals(["addInts"])).IsTrue().Because(
                $"`+` on string-typed variables, a property, and a qualified value all lack a `-`:\n{r.Dump()}");
            // Screened at collection, so nothing reached the backstop to be dropped.
            await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
            await Assert.That(r.Log.Any(l => l.Contains("phase typecheck"))).IsTrue().Because(
                $"the typed pass must have run — an empty index would pass this test by accident:\n{r.Dump()}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUTATO_FSHARP_TYPES", prior);
        }
    }

    [Test]
    [NotInParallel(TypedTierGroup)]
    public async Task Typed_tier_is_off_by_default_and_the_untyped_screens_stand_alone()
    {
        // The default, and what the corpus is actually mutated with. The typed tier is
        // opt-in because it was measured at no change in output across the corpus (#211);
        // this pins what that costs and what it does not.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Degraded =
                let addInts (a: int) (b: int) = a + b
                let greet (name: string) = "hi " + name
                let joinVars (a: string) (b: string) = a + b
            """);

        await Assert.That(r.Log.Any(l => l.Contains("phase typecheck"))).IsFalse().Because(
            $"no check should run without MUTATO_FSHARP_TYPES:\n{r.Dump()}");

        // The LITERAL half of the screen is syntactic and needs no types at all.
        var arith = r.Catalog.Where(m => m.Category == "Arithmetic").ToList();
        await Assert
            .That(arith.Select(m => m.MethodName).ToHashSet().SetEquals(["addInts"]))
            .IsTrue()
            .Because(r.Dump());
        await Assert
            .That(r.Catalog.Any(m => m.Category == "String" && m.MethodName == "greet"))
            .IsTrue()
            .Because(r.Dump());

        // And this is the cost of the default, stated rather than hidden: `+` on two
        // string-typed VARIABLES has no syntactic tell, so it is emitted and a type gate
        // rejects it. One diagnostic, no mutant either way — which is exactly why the
        // typed tier's 0.25% did not pay for itself. Since #240 the gate that catches it
        // is the in-process front-run rather than the fsc probe; the arm is the same arm.
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsTrue().Because(
            $"the untyped screen cannot see `joinVars`, so a type gate must catch it:\n{r.Dump()}");
    }

    /// <summary>
    /// The snippet both halves of the row-13 typed test run against. `same` and `diff` are
    /// the same call shape and differ only in whether the two arguments share a type, so a
    /// screen that fired on shape rather than on types would fail one of the two assertions.
    /// Both results are annotated: without a pinned result type the guard screens the site
    /// before row 13 is ever consulted, and the test would pass for the wrong reason.
    /// </summary>
    private const string ArgumentPairs = """
        namespace Probe

        type Pair =
            static member Join(a: string, b: string) = a.Length + b.Length
            static member Mix(a: string, n: int) = a.Length + n

        module Args =
            let same (x: string) (y: string) : int = Pair.Join(x, y)
            let diff (x: string) (n: int) : int = Pair.Mix(x, n)
        """;

    [Test]
    [NotInParallel(TypedTierGroup)]
    public async Task Row_13_swaps_same_typed_variable_arguments_only_under_the_typed_tier()
    {
        var prior = Environment.GetEnvironmentVariable("MUTATO_FSHARP_TYPES");
        Environment.SetEnvironmentVariable("MUTATO_FSHARP_TYPES", "1");
        try
        {
            // M6c (#211). Row 13 ships on same-class LITERAL pairs, which cannot see two
            // string-typed variables at all. `sameTypeByIndex` asks the checker instead.
            var r = Snippets.Rewrite(ArgumentPairs);

            var args = r.Catalog.Where(m => m.Category == "Argument").ToList();
            await Assert.That(args.Select(m => m.MethodName).ToHashSet().SetEquals(["same"])).IsTrue().Because(
                $"`Pair.Join(x, y)` is two strings and swappable; `Pair.Mix(x, n)` is a string and an int, and swapping it is a compile error, not a mutant:\n{r.Dump()}");
            // Declined at collection. A drop here would mean the type test admitted `diff`
            // and the backstop cleaned up after it — which is the failure mode the whole
            // measurement in `argSwaps` says row 13 cannot survive.
            await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
            await Assert.That(r.Log.Any(l => l.Contains("phase typecheck"))).IsTrue().Because(
                $"the typed pass must have run — an empty index declines everything and would pass the `diff` half by accident:\n{r.Dump()}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUTATO_FSHARP_TYPES", prior);
        }
    }

    [Test]
    [NotInParallel(TypedTierGroup)]
    public async Task Row_13_declines_both_argument_pairs_without_the_typed_tier()
    {
        // The other half, and the one that makes the test above mean something: with the
        // tier off, `same` and `diff` are indistinguishable — neither pair is a literal, so
        // the syntactic rule declines both. This is what M6c is worth on this snippet, and
        // on Giraffe it is worth exactly one further mutant (see `argSwaps`).
        var r = Snippets.Rewrite(ArgumentPairs);

        await Assert.That(r.Log.Any(l => l.Contains("phase typecheck"))).IsFalse().Because(
            $"no check should run without MUTATO_FSHARP_TYPES:\n{r.Dump()}");
        await Assert.That(r.Catalog.Any(m => m.Category == "Argument")).IsFalse().Because(
            $"the literal rule cannot admit a pair of variables:\n{r.Dump()}");
    }

    [Test]
    public async Task A_failed_mutated_compile_falls_back_to_the_original_sources()
    {
        // The last fail-open. Everything upstream — parse gate, backstop, bail paths —
        // exists to guarantee the forwarded argv compiles; this asserts what happens when
        // that guarantee is WRONG. Until this landed the answer was "the user's build
        // breaks", with no recovery, because the wrapper had already returned.
        //
        // The failure is manufactured honestly rather than mocked: `a + b` on two string
        // variables has no syntactic tell, so it is collected by default, and disabling
        // the backstop stops anything from catching the resulting `a - b`. That is
        // precisely the shape a future emitter bug would have.
        var r = Snippets.RunWrapper(
            """
            namespace Probe

            module Fallback =
                let joinVars (a: string) (b: string) = a + b
            """,
            new() { ["MUTATO_NO_BACKSTOP"] = "1" });

        var dump = string.Join("\n", r.Log.Select(l => "  log: " + l)) + "\n  output: " + r.Output;
        await Assert.That(r.Log.Any(l => l.Contains("mutated compile FAILED"))).IsTrue().Because(
            $"the manufactured failure did not occur, so this test proves nothing:\n{dump}");
        await Assert.That(r.ExitCode).IsEqualTo(0).Because($"the build should have been rescued:\n{dump}");

        // MSBuild's Fsc task scrapes tool output for error-shaped lines and fails the
        // build on them regardless of exit code, so the rescued attempt's diagnostics
        // must NOT reach it.
        await Assert.That(r.Output.Contains(": error FS")).IsFalse().Because(
            $"a replayed diagnostic would fail the build we just rescued:\n{dump}");

        // The rescued dll is the ORIGINAL sources, with none of the schemata the catalog
        // described — so the catalog must be emptied, or every mutant reports as a false
        // survivor against an assembly that cannot express them.
        await Assert.That(r.Catalog.Trim()).IsEqualTo("[]").Because(
            $"a stale catalog turns the rescue into a phantom wall of survivors:\n{dump}");
    }

    // Drives the shared MutantContext.ActiveId cell, so it shares ActivationTests' lane.
    [Test]
    [NotInParallel(Activation.NotInParallelGroup)]
    public async Task Signature_file_travels_with_its_relocated_implementation()
    {
        // #210. fsc pairs a signature file with its implementation by DIRECTORY +
        // BASENAME, not by argv adjacency. The rewriter relocates only `.fs` into the
        // mutant tree, so an unmirrored `.fsi` orphans the pair: FS0240 on a file that
        // holds no mutants, which the backstop cannot attribute and answers by bailing the
        // WHOLE project to pass-through. The failure mode is silent — the build succeeds
        // and the catalog is simply never written — which is why it shipped.
        var r = Snippets.Rewrite(
            """
            module Probe.Signed

            let add (a: int) (b: int) = a + b
            let big (x: int) = x > 10
            """,
            signature: """
            module Probe.Signed

            val add: a: int -> b: int -> int
            val big: x: int -> bool
            """);

        await Assert.That(r.Log.Any(l => l.Contains("BAIL"))).IsFalse().Because(
            $"the signature file orphaned its implementation:\n{r.Dump()}");
        await Assert.That(r.Catalog.Count).IsEqualTo(3).Because(
            $"`+` plus the {{shift, negation}} relational set on `>`:\n{r.Dump()}");
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());

        // The mirrored signature constrains the implementation, so it is also the shape
        // that would reject a schemata whose type drifted: prove the mutants still land.
        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();
        // 10 is load-bearing: `>` -> `>=` is the one relational arm that diverges only
        // ON the boundary.
        (string Method, object?[] Args)[] grid =
            [("add", [1, 2]), ("big", [9]), ("big", [10]), ("big", [11])];

        foreach (var p in grid)
        {
            await Assert.That(Snippets.Call(mutated, "Probe.Signed", p.Method, p.Args))
                .IsEqualTo(Snippets.Call(pristine, "Probe.Signed", p.Method, p.Args))
                .Because($"baseline divergence at {p.Method} — instrumentation changed inactive behaviour");
        }

        foreach (var m in r.Catalog)
        {
            using var _ = new Activation(m.Id);
            var flipped = grid.Any(p =>
                !Equals(Snippets.Call(mutated, "Probe.Signed", p.Method, p.Args),
                        Snippets.Call(pristine, "Probe.Signed", p.Method, p.Args)));
            await Assert.That(flipped).IsTrue().Because($"mutant #{m.Id} ({m.Symbol}) never diverges:\n{r.Dump()}");
        }
    }
}
