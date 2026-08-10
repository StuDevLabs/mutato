namespace FscRewriter.Tests;

/// <summary>
/// #277 — the two halves of the diagnostic carve-out that only work together.
///
/// <para><b>Half 1, discovery.</b> The registry's name list knows the BCL's thirteen printf
/// functions and nothing else, so row 14's N floor never fired on a wrapper. A curried call
/// whose bare string argument carries a conversion specifier names its callee a printf
/// wrapper <i>in this file</i>, and the wrapper then earns what a BCL name gets: its format
/// argument carved whether or not that literal carries a specifier, and its statement form
/// read as diagnostic.</para>
///
/// <para><b>Half 2, the look-through.</b> Row 14's site is the head of a sequential, and the
/// head is `if debug then dprintf "…"` — a <c>SynExpr.IfThenElse</c>, which <c>appCall</c>
/// reads as no call at all, so the name list was never consulted. On Fantomas.FCS's
/// <c>LexFilter.fs</c> that is 101 mutants, 74 of them manufactured survivors (#243).</para>
///
/// <para><b>The boundary.</b> The unwrap is sound only for a call that is diagnostic
/// <i>and effect-free</i>: <c>if c then failwith "…"</c> is control flow and removing it is a
/// real mutant. FSharp.Stats holds 57 such statements. So the look-through consults the
/// printf half of the registry only — <c>failwithf</c> subtracted from it despite carrying a
/// format — plus whatever this file discovered, and a discovered name is admitted only if
/// every maximal use of it in the file discards its result (#274's <c>failf</c>).</para>
/// </summary>
public class ConditionalDiagnosticTests
{
    private static HashSet<string> Removals(Rewritten r) =>
        r.Catalog.Where(m => m.Category == "BlockRemoval").Select(m => m.MethodName).ToHashSet();

    private static HashSet<string> StringSites(Rewritten r) =>
        r.Catalog.Where(m => m.Category == "String").Select(m => m.Op).ToHashSet();

    [Test]
    public async Task A_discovered_wrapper_behind_a_conditional_is_screened()
    {
        // `Fantomas.FCS`'s shape verbatim in form: a module-level `debug` flag, a wrapper the
        // name list has never heard of, and the call on the line after the `then`. `keeper`
        // is the control — the same statement shape with an ordinary call in it.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Noisy =
                let debug = false
                let dprintf fmt = Printf.kprintf ignore fmt

                let sameLine (a: int) =
                    if debug then dprintf "value %d\n" a
                    a + 1

                let nextLine (a: int) =
                    if debug then
                        dprintf "value again %d\n" a
                    a + 2

                let inAnArm (a: int) =
                    if debug then (match a with 0 -> dprintf "zero\n" | _ -> ())
                    a + 3

                let keeper (a: int) =
                    if debug then ignore (a + 1)
                    a + 4
            """);

        await Assert.That(Removals(r).SetEquals(["keeper"])).IsTrue().Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task A_discovered_wrappers_format_argument_is_carved_whether_or_not_it_carries_a_specifier()
    {
        // The other half of #243's measurement: 32 of `LexFilter.fs`'s 133 rows were String
        // mutants on `dprintf` literals with NO specifier, which #214's shape rule cannot
        // see. Once the file has named `dprintf` a wrapper, its format argument is a message
        // literal at every call site — and only its format argument, because the registry is
        // positional and must stay so.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Mixed =
                let debug = false
                let dprintf fmt = Printf.kprintf ignore fmt

                let go (a: int) =
                    if debug then dprintf "carries %d\n" a
                    if debug then dprintf "quiet\n"
                    if debug then dprintf "%s" "plain-arg"
                    a + 1
            """);

        var sites = StringSites(r);
        await Assert.That(sites.Contains("\"quiet\\n\"")).IsFalse().Because(
            $"the discovered wrapper's specifier-free format still mutates:\n{r.Dump()}");
        await Assert.That(sites.Contains("\"plain-arg\"")).IsTrue().Because(
            $"the carve-out stopped being positional:\n{r.Dump()}");
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task A_raising_wrapper_used_as_a_value_is_not_discovered()
    {
        // #274's counter-example, and the reason discovery needs a veto at all.
        // FSharp.SystemTextJson's `failf` is `Printf.kprintf (JsonException >> raise)` —
        // shape-identical to `dprintf` and opposite in effect, and a DISCOVERED name is by
        // construction not on the `failwith`/`invalidArg` list that guards the boundary.
        //
        // A never-returning wrapper types as `'a`, so it fits every unit position a printer
        // does and no use-site shape separates them there — but `'a` also fits every VALUE
        // position, and a printer cannot. One use as a value is the proof, and it is what
        // that target's `Union.fs` has: `| ValueNone -> failf "…"`.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Raising =
                let failf fmt = Printf.kprintf (fun s -> raise (System.Exception s)) fmt

                let name (n: int) : string =
                    match n with
                    | 0 -> "zero"
                    | _ -> failf "unknown %d" n

                let pick (n: int) =
                    if n < 0 then failf "negative %d" n
                    n + 1
            """);

        await Assert.That(Removals(r).Contains("pick")).IsTrue().Because(
            $"a raising guard was screened as a diagnostic statement:\n{r.Dump()}");
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task The_raising_half_of_the_registry_is_not_unwrapped()
    {
        // The boundary stated as a list. `failwithf` is the one that has to be subtracted by
        // hand: it carries a format, so it lives in `printfFormatArg` beside `printfn`, and
        // it raises. FSharp.Stats holds 57 `if <cond> then <failwith*/invalidArg/…>`
        // statements — argument-validation guards in a statistics library, which is exactly
        // the code a mutation tester should be asking about.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Guards =
                let a (n: int) =
                    if n < 0 then failwith "negative"
                    n + 1

                let b (n: int) =
                    if n < 0 then failwithf "negative %d" n
                    n + 2

                let c (n: int) =
                    if n < 0 then invalidArg "n" "negative"
                    n + 3

                let d (n: int) =
                    if n < 0 then invalidOp "negative"
                    n + 4

                let e (s: string) =
                    if isNull (box s) then nullArg "s"
                    s.Length

                let f (n: int) =
                    if n < 0 then raise (System.ArgumentException "negative")
                    n + 5
            """);

        await Assert.That(Removals(r).SetEquals(["a", "b", "c", "d", "e", "f"])).IsTrue().Because(
            $"a raising guard was screened as a diagnostic statement:\n{r.Dump()}");
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task A_bcl_print_behind_a_conditional_is_screened()
    {
        // The look-through's other consumer, and the one that needs no discovery: the
        // thirteen names were always in the registry, and the `if` was what hid them.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Bcl =
                let verbose = false

                let go (a: int) =
                    if verbose then printfn "value %d" a
                    a + 1

                let keeper (a: int) =
                    if verbose then ignore (a + 1)
                    a + 2
            """);

        await Assert.That(Removals(r).SetEquals(["keeper"])).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task An_if_with_an_else_is_not_unwrapped()
    {
        // The look-through is else-less only. An `if/else` in statement position is two
        // branches, and removing the pair asks a different question from removing a print:
        // the else arm is behaviour whatever the then arm writes.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Branched =
                let debug = false
                let dprintf fmt = Printf.kprintf ignore fmt

                let go (a: int) =
                    if debug then dprintf "on %d\n" a else dprintf "off %d\n" a
                    a + 1
            """);

        await Assert.That(Removals(r).Contains("go")).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task A_wrapper_with_no_specifier_carrying_call_in_the_file_is_not_discovered()
    {
        // The stated limit of per-file discovery, fixtured as an absence so it is a decision
        // rather than a gap: `logf` is a printf wrapper by declaration, and this file gives
        // no evidence of it. Discovery is by USE because the alternative is a cross-file
        // pass — `dprintf` is declared in `ildiag.fs` and used in `LexFilter.fs`, and under
        // `--files` scoping the declaring file may not even be parsed.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Undiscovered =
                let debug = false
                let logf fmt = Printf.kprintf ignore fmt

                let go (a: int) =
                    if debug then logf "quiet"
                    a + 1
            """);

        await Assert.That(Removals(r).Contains("go")).IsTrue().Because(r.Dump());
        await Assert.That(StringSites(r).Contains("\"quiet\"")).IsTrue().Because(r.Dump());
    }

    [Test]
    [NotInParallel(Activation.NotInParallelGroup)]
    public async Task The_screened_statement_is_still_inert_and_its_neighbours_still_fire()
    {
        // A screen is only worth anything if it removed the right mutant and nothing else:
        // the file still instruments, still compiles, still behaves identically at baseline,
        // and the ordinary statement beside the screened one still activates.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Live =
                let debug = false
                let dprintf fmt = Printf.kprintf ignore fmt

                let run (a: int) =
                    let acc = ResizeArray<int>()
                    if debug then dprintf "adding %d\n" a
                    acc.Add a
                    acc.Count
            """);

        var removals = r.Catalog.Where(m => m.Category == "BlockRemoval").ToList();
        await Assert.That(removals.Select(m => m.LineText.Trim()).ToHashSet().SetEquals(["acc.Add a"]))
            .IsTrue().Because(r.Dump());

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();
        object? Run(System.Reflection.Assembly asm) => Snippets.Call(asm, "Probe.Live", "run", [5]);

        await Assert.That(Run(mutated)).IsEqualTo(Run(pristine)).Because(
            "baseline divergence — instrumentation changed inactive behaviour");

        using var _ = new Activation(removals.Single().Id);
        await Assert.That(Run(mutated)).IsEqualTo(0).Because(
            $"the surviving statement removal never took effect:\n{r.Dump()}");
    }
}
