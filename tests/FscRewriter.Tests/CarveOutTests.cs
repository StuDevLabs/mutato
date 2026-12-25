using Mutato;

namespace FscRewriter.Tests;

/// <summary>
/// M5 — the carve-out registry, and the String-literal operator that is its first
/// consumer. Two independent rules, asserted the same way: the carved literal produces no
/// String mutant, and a plain literal in the *same call* still does — a carve-out that
/// swallowed everything would pass a one-sided test.
/// <para>
/// Every snippet round-trips through the real fsc, so "no String mutant on the format
/// argument" also means "and the printf carve-out was never needed by the backstop": if
/// the carve-out leaked, the format mutant would either be dropped (a
/// <c>backstop dropped</c> line) or brick the mutated compile outright.
/// </para>
/// </summary>
public class CarveOutTests
{
    /// <summary>The literal texts (with quotes) the catalog carries a String mutant for.</summary>
    private static HashSet<string> StringSites(Catalogued r) =>
        r.Catalog.Where(m => m.Category == "String").Select(m => m.Op).ToHashSet();

    [Test]
    public async Task String_literal_becomes_empty()
    {
        var r = Snippets.Rewrite("""
            namespace Probe

            module Strings =
                let greet (name: string) = "Hello, " + name
                let tag () = "beta"
            """);

        var lits = r.Catalog.Where(m => m.Category == "String").ToList();
        await Assert.That(lits.Select(m => m.Op).ToHashSet().SetEquals(["\"Hello, \"", "\"beta\""]))
            .IsTrue().Because(r.Dump());
        await Assert.That(lits.All(m => m.To == "\"\"")).IsTrue().Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task String_mutant_activates()
    {
        var r = Snippets.Rewrite("""
            namespace Probe

            module Strings =
                let tag () = "beta"
            """);

        var m = r.Catalog.Single(x => x.Category == "String");
        var asm = r.LoadMutated();
        await Assert.That(Snippets.Call(asm, "Probe.Strings", "tag", [])).IsEqualTo("beta");
        using (new Activation(m.Id))
        {
            await Assert.That(Snippets.Call(asm, "Probe.Strings", "tag", [])).IsEqualTo("");
        }
        await Assert.That(Snippets.Call(asm, "Probe.Strings", "tag", [])).IsEqualTo("beta");
    }

    [Test]
    public async Task Empty_literal_is_skipped()
    {
        // `""` has no emptier form — the F# roadmap skips it rather than substituting the
        // C# front-end's marker value, which would be a same-length equivalent here.
        var r = Snippets.Collect("""
            namespace Probe

            module Empties =
                let blank () = ""
            """);

        await Assert.That(r.Catalog.Any(m => m.Category == "String")).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task Printf_family_format_arguments_are_carved_out()
    {
        // Every printf shape the registry knows, each paired with a plain string argument
        // in the same call. The format literals all carry a conversion specifier, so a
        // leak is a hard type error at the mutated compile, not a silent survivor.
        var r = Snippets.Rewrite("""
            namespace Probe

            open System.IO
            open System.Text

            module Formats =
                let a (x: string) = sprintf "sprintf-fmt %s" x
                let b (x: string) = printf "printf-fmt %s" x
                let c (x: string) = printfn "printfn-fmt %s" x
                let d (x: string) = eprintf "eprintf-fmt %s" x
                let e (x: string) = eprintfn "eprintfn-fmt %s" x
                let f (x: string) : int = failwithf "failwithf-fmt %s" x
                let g (w: TextWriter) (x: string) = fprintf w "fprintf-fmt %s" x
                let h (w: TextWriter) (x: string) = fprintfn w "fprintfn-fmt %s" x
                let i (b: StringBuilder) (x: string) = Printf.bprintf b "bprintf-fmt %s" x
                let j (x: string) = Printf.kprintf id "kprintf-fmt %s" x
                let k (x: string) = Printf.ksprintf id "ksprintf-fmt %s" x
                let l (w: TextWriter) (x: string) = Printf.kfprintf id w "kfprintf-fmt %s" x
                let m (b: StringBuilder) (x: string) = Printf.kbprintf id b "kbprintf-fmt %s" x
                let plain () = sprintf "%s" "not-a-format"
            """);

        var sites = StringSites(r);
        var leaked = sites.Where(s => s.Contains("-fmt")).ToList();
        await Assert.That(leaked).IsEmpty().Because($"format literals leaked: {string.Join(", ", leaked)}\n{r.Dump()}");

        // The other half of the rule: a non-format string argument to the very same
        // function is ordinary text and still mutates.
        await Assert.That(sites.Contains("\"not-a-format\"")).IsTrue().Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task Diagnostic_message_arguments_are_carved_out()
    {
        var r = Snippets.Collect("""
            namespace Probe

            open System
            open System.Diagnostics

            module Messages =
                let a () : int = failwith "failwith-msg"
                let b (x: string) : int = failwithf "%s and failwithf-msg" x
                let c (n: int) = if n < 0 then invalidArg "invalidArg-name" "invalidArg-msg"
                let d () = invalidOp "invalidOp-msg"
                let e (s: string) = if isNull (box s) then nullArg "nullArg-name"
                let f () = raise (ArgumentException "ctor-msg")
                let g () = raise (InvalidOperationException("ctor-msg-2", null))
                let h (ok: bool) = Debug.Assert(ok, "assert-msg")
                let i () = "kept"
            """);

        var sites = StringSites(r);
        var leaked = sites.Where(s => s.Contains("-msg") || s.Contains("-name")).ToList();
        await Assert
            .That(leaked)
            .IsEmpty()
            .Because($"message literals leaked: {string.Join(", ", leaked)}\n{r.Dump()}");
        await Assert.That(sites.Contains("\"kept\"")).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task Invariants_get_no_mutant_at_all()
    {
        // The C# registry's Carve.Invariant: nothing inside an assert or a ThrowIf* guard is
        // mutated, and the call is not removed: applied, fully qualified, or piped either way
        // round, and a guarded `if … then Debug.Fail` is not removed either. Only the `if`'s
        // own `n = 5` is left in Check.
        var r = Snippets.Rewrite("""
            namespace Probe

            open System
            open System.Diagnostics

            type Guards() =
                member _.Check(s: string, n: int) =
                    Debug.Assert(n > 0 && not (isNull s), "assert-msg")
                    Trace.Assert(n < 100)
                    System.Diagnostics.Debug.Assert(n <> 7)
                    ArgumentOutOfRangeException.ThrowIfGreaterThan(n, 10 - 1)
                    ArgumentNullException.ThrowIfNull s
                    (n = 6, box n) |> ObjectDisposedException.ThrowIf
                    ArgumentOutOfRangeException.ThrowIfNegative <| n - 1
                    if n = 5 then Debug.Fail "fail-msg"
                    printfn "%d" n
                member _.Kept(n: int) = n > 3
                member _.Cancel(ct: System.Threading.CancellationToken, cts: System.Threading.CancellationTokenSource) =
                    ct.ThrowIfCancellationRequested()
                    cts.Token.ThrowIfCancellationRequested()
                    (id cts.Token).ThrowIfCancellationRequested()
                    () |> (id ct).ThrowIfCancellationRequested
                    printfn "%d" 1
            """);

        var inCheck = r.Catalog.Where(m => m.MethodName.Contains("Check")).ToList();
        await Assert.That(inCheck).IsNotEmpty().Because(r.Dump());
        await Assert.That(inCheck.All(m => m.StartLine == 15 && m.Category == "Equality")).IsTrue().Because(r.Dump());
        await Assert.That(r.Catalog).Contains(m => m.MethodName.Contains("Kept")).Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.MethodName.Contains("Cancel") && m.Category == "BlockRemoval"))
            .IsEmpty().Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task The_assert_keyword_is_an_invariant()
    {
        // F# compiles `assert` to Debug.Assert: nothing in one is mutated, it is not removed, and each counts once
        // among the exclusions, as a Debug.Assert call does.
        var r = Snippets.Rewrite("""
            namespace Probe

            open System.Diagnostics

            module Asserts =
                let keyword (xs: int list) =
                    assert (xs.Length > 0)
                    assert(List.exists (fun x -> x = 1) xs)
                    if xs.IsEmpty then assert false
                    printfn "%d" 1
                let call (xs: int list) =
                    Debug.Assert(xs.Length > 0)
                    Debug.Assert (xs.Length > 0, "none")
                    printfn "%d" 1
                let kept (xs: int list) = xs.Length > 0
            """);

        string[] inAsserts = ["BlockRemoval", "Comparison", "Equality", "ModuleFn", "LogicalOperand"];
        await Assert.That(r.Catalog.Where(m => m.MethodName != "kept" && inAsserts.Contains(m.Category))).IsEmpty()
            .Because(r.Dump());
        await Assert.That(r.Catalog).Contains(m => m.MethodName == "kept" && m.Category == "Comparison")
            .Because(r.Dump());
        await Assert.That(r.Recovery!.ExcludedCount(Exclusions.Invariant, Exclusions.Call)).IsEqualTo(5)
            .Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task A_look_alike_invariant_keeps_its_mutants()
    {
        // Untyped F# cannot resolve `Debug`, so a type this file declares under the same name
        // is not the BCL's, and a qualifier that is not the BCL namespace is not either.
        var r = Snippets.Collect("""
            namespace Probe

            module Debug =
                let Assert (c: bool) = if not c then failwith "no"

            module Mine =
                module ArgumentNullException =
                    let ThrowIfNull (x: obj) = ()

            module Uses =
                let a (n: int) = Debug.Assert(n > 0)
                let b (n: int) = Mine.ArgumentNullException.ThrowIfNull(box (n + 1))
            """);

        await Assert.That(r.Catalog).Contains(m => m.MethodName == "a" && m.Category == "Comparison").Because(r.Dump());
        await Assert.That(r.Catalog).Contains(m => m.MethodName == "b" && m.Category == "Arithmetic").Because(r.Dump());
    }

    [Test]
    public async Task Logger_message_arguments_are_carved_out()
    {
        // Structural, not nominal: the registry keys on the method NAME, so a local type
        // with the ILogger shape exercises the same rule without dragging the
        // Microsoft.Extensions.Logging package into the snippet's reference closure.
        var r = Snippets.Collect("""
            namespace Probe

            type Log() =
                member _.LogInformation(msg: string) = ignore msg
                member _.LogError(msg: string, arg: string) = ignore (msg, arg)

            module Calls =
                let go (l: Log) =
                    l.LogInformation("info-msg")
                    l.LogError("error-msg", "error-arg")
                    "kept"
            """);

        var sites = StringSites(r);
        var leaked = sites.Where(s => s.Contains("-msg") || s.Contains("-arg")).ToList();
        await Assert.That(leaked).IsEmpty().Because($"logger literals leaked: {string.Join(", ", leaked)}\n{r.Dump()}");
        await Assert.That(sites.Contains("\"kept\"")).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task Printf_wrappers_are_carved_out_by_specifier_not_by_name()
    {
        // The registry's name list knows only the BCL's printf functions, so a user-defined
        // wrapper (a `dprintf`) would leak its format literal to the backstop. The rule is
        // the literal's SHAPE, so the name is irrelevant. Each wrapper is
        // paired with a plain argument in the same call, as the BCL fixture is.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Wrappers =
                let dprintf fmt = Printf.kprintf ignore fmt
                let logf fmt = Printf.kprintf ignore fmt

                let a (n: int) = dprintf "dprintf-fmt %d\n" n
                let b (s: string) = logf "logf-fmt %s / %A" s (box s)
                let c (n: int) = dprintf "widths-fmt %+8.3f %04d" (float n) n
                let d () = dprintf "%s" "plain-arg"
                let e () = ignore "100%% done"

                // The format is the LAST argument of its application — partial application
                // into a higher-order function, and the pipe. This is why the scan cannot
                // be narrowed to "arguments with something after them": `dprintf ""` here
                // is `unit`, not `int -> unit`, so the mutant is an FS0001 that takes the
                // whole file with it.
                let f (xs: int list) = xs |> List.iter (dprintf "iter-fmt %d\n")
                let g (n: int) = n |> dprintf "pipe-fmt %d\n"
            """);

        var sites = StringSites(r);
        var leaked = sites.Where(s => s.Contains("-fmt")).ToList();
        await Assert
            .That(leaked)
            .IsEmpty()
            .Because($"wrapper format literals leaked: {string.Join(", ", leaked)}\n{r.Dump()}");

        // The rule is the specifier, not the call: a plain argument to a wrapper still
        // mutates, and a literal whose only `%` is the `%%` escape carries no argument, so
        // emptying it is type-preserving and it is deliberately left alone.
        await Assert.That(sites.Contains("\"plain-arg\"")).IsTrue().Because(r.Dump());
        await Assert.That(sites.Contains("\"100%% done\"")).IsTrue().Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task Carve_out_is_positional_not_whole_call()
    {
        // The narrow reading of the printf law: only the format ARGUMENT is type-locked.
        // `Console.WriteLine` shares no name with the registry and must be untouched, and
        // a plain string in argument 1 of `sprintf` is ordinary data.
        var r = Snippets.Collect("""
            namespace Probe

            module Positional =
                let a () = sprintf "%s/%s" "left" "right"
                let b () = System.Console.WriteLine "console-text"
            """);

        var sites = StringSites(r);
        await Assert.That(sites.Contains("\"%s/%s\"")).IsFalse().Because(r.Dump());
        foreach (var kept in (string[])["\"left\"", "\"right\"", "\"console-text\""])
        {
            await Assert.That(sites.Contains(kept)).IsTrue().Because($"{kept} missing:\n{r.Dump()}");
        }
    }

    [Test]
    public async Task Multiline_string_literals_are_screened_out()
    {
        // A triple-quoted literal is in `unshiftableSpans`, so the M3 re-indent screen
        // refuses it: copying it into the schema's dormant `else` arm would pad lines
        // INSIDE the value — a silent baseline change no gate could see.
        var r = Snippets.Rewrite(""""
            namespace Probe

            module Multi =
                let banner () =
                    """
                    line one
                    line two
                    """
            """");

        await Assert.That(r.Catalog.Any(m => m.Category == "String")).IsFalse().Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }
}
