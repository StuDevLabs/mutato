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
        // the three-way relational set; the single-replacement families stay at one.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Sets =
                let lt (a: int) (b: int) = a < b
                let ge (a: int) (b: int) = a >= b
                let eq (a: int) (b: int) = a = b
                let add (a: int) (b: int) = a + b
            """);

        var lt = r.Catalog.Where(m => m.MethodName == "lt").ToList();
        await Assert.That(lt.Select(m => m.To).ToHashSet().SetEquals(["<=", ">", ">="])).IsTrue().Because(r.Dump());
        var ge = r.Catalog.Where(m => m.MethodName == "ge").ToList();
        await Assert.That(ge.Select(m => m.To).ToHashSet().SetEquals([">", "<=", "<"])).IsTrue().Because(r.Dump());
        await Assert.That(r.Catalog.Count(m => m.MethodName == "eq")).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog.Count(m => m.MethodName == "add")).IsEqualTo(1).Because(r.Dump());

        // The set shares one site: same span, distinct ids, and each arm's Replacement is
        // the original slice carrying that arm's operator.
        await Assert.That(lt.Select(m => (m.StartLine, m.StartColumn, m.EndLine, m.EndColumn)).Distinct().Count())
            .IsEqualTo(1).Because($"the set must be attributed to ONE site:\n{r.Dump()}");
        await Assert.That(lt.Select(m => m.Id).Distinct().Count()).IsEqualTo(3).Because(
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
        // syntactic screens can't see. The backstop must drop exactly that mutant —
        // the int-typed `+` inside the operator's own body stays and compiles.
        var r = Snippets.Rewrite("""
            namespace Probe

            type V =
                | V of int

                static member (+) (V a, V b) = V (a + b)

            module VOps =
                let combine (a: V) (b: V) = a + b
            """);
        await Assert.That(r.Log.Any(l => l.Contains("backstop dropped"))).IsTrue().Because(
            $"expected a backstop drop for combine's `+` on V:\n{r.Dump()}");
        await Assert.That(r.Catalog.Count).IsEqualTo(1).Because(r.Dump());
        await Assert.That(r.Catalog[0].DeclaringType).IsEqualTo("Probe.V").Because(
            $"the survivor must be the int `+` inside the (+) member, not combine's:\n{r.Dump()}");
    }

    [Test]
    public async Task Comparison_sets_add_no_backstop_pressure()
    {
        // The three-way relational set is free at the backstop, and the reason is a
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
        await Assert.That(r.Catalog.Count).IsEqualTo(6).Because(
            $"both sites must keep all three relational siblings:\n{r.Dump()}");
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
        // Sites: +, >, &&, <, +, *, - — seven, none doubled. Mutants: eleven, because the
        // two comparisons each carry the three-way relational set (M2).
        await Assert.That(sites.Distinct().Count()).IsEqualTo(7).Because(r.Dump());
        await Assert.That(r.Catalog.Count).IsEqualTo(11).Because(r.Dump());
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
}
