using System.Reflection;

namespace FscRewriter.Tests;

/// <summary>
/// Tranche 3 of <c>docs/ROADMAP-MUTATORS-FSHARP.md</c>, rows 15-17 — the BCL surface.
/// F# calls the same BCL C# does, so these are the C# roadmap's string-method and
/// <c>Math</c>/<c>DateTime</c> rows plus the one BCL table the C# front-end has shipped
/// (<c>LinqSwaps</c>), reached through the two spellings F# gives a BCL call: an instance
/// <c>.Method(…)</c> and a type-qualified <c>Math.Min(…)</c>.
/// <para>
/// The rows are proved not by a semantic model but by CLOSURE UNDER OVERLOAD — every pair in
/// the table has an arity- and type-matching sibling for each of the original's overloads, so
/// a compiling original guarantees a compiling swap. The two places that closure fails are
/// what the absence tests below pin: <c>Any() → All()</c> (closed only above zero arguments)
/// and <c>Math.Round ↔ Math.Truncate</c> (closed only AT one argument). The C# copies of
/// the <c>Math</c> and <c>DateTime</c> tables are <c>SiblingSwap.Math</c> and
/// <c>SiblingSwap.DateTime</c>, pinned by the C# rewriter's <c>MathMethodTests</c> and
/// <c>DateTimeUnitTests</c>.
/// </para>
/// </summary>
public class Tranche3Tests
{
    private const string Rows = """
        namespace Probe

        open System
        open System.Linq

        module T3 =
            let prefixed (s: string) : bool = s.StartsWith("ab")
            let lowered (s: string) : string = s.ToLowerInvariant()
            let trimmed (s: string) : string = s.TrimEnd('/')
            let padded (s: string) : string = s.PadLeft(4, '0')
            let found (s: string) : int = s.IndexOf('a')
            let decoded (s: string) : string = s.Replace('/', '_')
            let unescaped (s: string) : string = s.Replace("%2F", "/")
            let shifted (t: DateTime) : DateTime = t.AddDays(1.0)
            let span (n: float) : TimeSpan = TimeSpan.FromSeconds(n)
            let bounded (a: int) (b: int) : int = Math.Min(a, b)
            let floored (x: float) : float = Math.Floor(x)
            let anyBig (xs: int seq) : bool = xs.Any(fun x -> x > 5)
            let firstOf (xs: int seq) : int = xs.First()
        """;

    // Boundary-covering, as every tranche's grid is. `found` needs a string whose first and
    // last `a` differ, or IndexOf and LastIndexOf agree and the swap looks dead; `anyBig`
    // needs 5 and 6 to separate the three relational arms riding on `x > 5` from each other
    // and from the `Any → All` swap sharing the same call.
    private static List<(string Method, object?[] Args)> Grid() =>
    [
        ("prefixed", ["abc"]), ("prefixed", ["xyz"]),
        ("lowered", ["AB"]),
        ("trimmed", ["a/"]),
        ("padded", ["7"]),
        ("found", ["aba"]), ("found", ["zzz"]),
        ("decoded", ["a/b_c"]),
        ("unescaped", ["a%2Fb/c"]),
        ("shifted", [new DateTime(2020, 1, 1)]),
        ("span", [60.0]),
        ("bounded", [1, 2]),
        ("floored", [1.5]),
        ("anyBig", [new[] { 1, 9 }]), ("anyBig", [new[] { 5 }]), ("anyBig", [new[] { 6 }]),
        ("firstOf", [new[] { 1, 2 }]),
    ];

    /// <summary>
    /// A mutant that throws is still a divergence, and this tranche has one by construction:
    /// blanking the first argument of <c>Replace("%2F", "/")</c> makes it
    /// <c>ArgumentException</c>, not a different string. Reporting the exception TYPE keeps
    /// that readable as a value while still failing loudly if the pristine assembly throws.
    /// </summary>
    private static object? Probe(Assembly asm, (string Method, object?[] Args) p)
    {
        try
        {
            return Snippets.Call(asm, "Probe.T3", p.Method, p.Args);
        }
        catch (TargetInvocationException e)
        {
            return "!" + e.InnerException!.GetType().Name;
        }
    }

    [Test]
    public async Task Every_tranche_3_row_is_catalogued_inert_and_live()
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

        // Row 15 — the swap replaces the METHOD token only; the receiver, the argument list
        // and every bit of spacing stand. Same shape as row 10, one level of qualification in.
        await Row("StringMethod", "prefixed", "EndsWith");
        await Row("StringMethod", "lowered", "ToUpperInvariant");
        await Row("StringMethod", "trimmed", "TrimStart");
        await Row("StringMethod", "padded", "PadRight");
        await Row("StringMethod", "found", "LastIndexOf");

        // Row 16 — two mutants per site, and they put different questions. The operand swap
        // ("does the direction of this substitution matter?") comes from row 13 admitting the
        // pair on the CALLEE's signature rather than on the arguments being same-class
        // literals, which is what extends it past `Replace('/', '_')` to any two-argument
        // `Replace`. The no-op ("is the substitution asserted at all?") is this row's own.
        await Row("Argument", "decoded", "s.Replace('_', '/')");
        await Row("Argument", "unescaped", "s.Replace(\"/\", \"%2F\")");
        await Row("Unwrap", "decoded", "s");
        await Row("Unwrap", "unescaped", "s");

        // Row 17 — the instance half is a `.Method(…)` name swap like row 15; the static half
        // is a module-qualified name and rides row 10's branch.
        await Row("DateTime", "shifted", "AddHours");
        await Row("DateTime", "span", "FromMinutes");
        await Row("Math", "bounded", "Max");
        await Row("Math", "floored", "Ceiling");

        // The reused C# `LinqSwaps` table, in the instance spelling.
        await Row("Linq", "anyBig", "All");
        await Row("Linq", "firstOf", "Last");

        // Nothing reached the backstop. Closure under overload is the whole claim of this
        // tranche: a drop here means a pair in the table is not closed and the row is leaning
        // on the compile gate, which on F# risks the whole file (M5's law).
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
    public async Task The_two_pairs_that_are_not_closed_under_overload_are_screened()
    {
        // Both absences are the F# spelling of the arity check the C# side runs against the
        // semantic model, and both would otherwise be a backstop drop — which on F# is never
        // just one lost mutant, because the recovery of last resort is the whole file.
        //
        //  * `Enumerable.All` always takes a predicate while `Any` has both forms, so
        //    `xs.Any()` has no swap and `xs.Any(p)` does. The C# table guards the same
        //    defect with an exact arity match; untyped, the only arity fact in reach is the `()` argument.
        //  * `Math.Round` has 1-, 2- and 3-argument overloads and `Math.Truncate` only the
        //    1-argument form, so a tupled `Round(x, 2)` has no swap (the one-argument
        //    form is `Round_and_Truncate_swap_only_at_one_argument`'s). `Math.Floor ↔
        //    Math.Ceiling` beside it is closed, and carries its mutant, which is what pins this
        //    as an arity rule rather than a blanket "no `Math` here".
        var r = Snippets.Rewrite("""
            namespace Probe

            open System
            open System.Linq

            module Unclosed =
                let nonEmpty (xs: int seq) : bool = xs.Any()
                let allBig (xs: int seq) : bool = xs.Any(fun x -> x > 5)
                let rounded (x: float) : float = Math.Round(x, 2)
                let floored (x: float) : float = Math.Floor(x)
            """);

        var linq = r.Catalog.Where(m => m.Category == "Linq").Select(m => m.MethodName).ToHashSet();
        await Assert.That(linq.SetEquals(["allBig"])).IsTrue().Because(
            $"only the predicate form of `Any` has an `All` sibling:\n{r.Dump()}");

        var math = r.Catalog.Where(m => m.Category == "Math").Select(m => m.MethodName).ToHashSet();
        await Assert.That(math.SetEquals(["floored"])).IsTrue().Because(
            $"`Round(x, 2)` has no `Truncate` twin and must not be swapped:\n{r.Dump()}");

        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task Round_and_Truncate_swap_only_at_one_argument()
    {
        // `Round ↔ Truncate` is in the static `Math` table on both front-ends. Both
        // one-argument overloads (`float`, `decimal`) have a twin; `digits` and
        // `MidpointRounding` do not, so a tupled argument is refused at collection time
        // rather than left to the backstop, which on F# would take the whole file. So is a
        // named argument: `Round`'s parameter is `a` and `Truncate`'s is `d`.
        var r = Snippets.Rewrite("""
            namespace Probe

            open System

            module Rounding =
                let rounded (x: float) : float = Math.Round(x)
                let roundedM (x: decimal) : decimal = Math.Round x
                let truncated (x: float) : float = Math.Truncate(x)
                let truncatedM (x: decimal) : decimal = Math.Truncate(x)
                let digits (x: float) : float = Math.Round(x, 2)
                let away (x: float) : float = Math.Round(x, MidpointRounding.AwayFromZero)
                let both (x: decimal) : decimal = Math.Round(x, 1, MidpointRounding.ToEven)
                // a named argument keeps its name, and the twin's parameter has another
                let namedRound (x: float) : float = Math.Round(a = x)
                let namedTruncate (x: float) : float = Math.Truncate(d = x)
            """);

        var rows = r.Catalog.Where(m => m.Category == "Math").Select(m => $"{m.MethodName} {m.To}").ToHashSet();
        await Assert.That(rows.SetEquals([
                "rounded Truncate",
                "roundedM Truncate",
                "truncated Round",
                "truncatedM Round"
            ]))
            .IsTrue().Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());

        // Inert at baseline, live when selected: 2.7 rounds up and truncates down.
        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();
        foreach (var m in r.Catalog.Where(m => m.Category == "Math"))
        {
            object?[] args = [m.MethodName.EndsWith('M') ? 2.7m : (object)2.7];

            object? Probe(Assembly asm) => Snippets.Call(asm, "Probe.Rounding", m.MethodName, args);

            await Assert.That(Probe(mutated)).IsEqualTo(Probe(pristine)).Because(m.MethodName);
            using var _ = new Activation(m.Id);
            await Assert.That(Probe(mutated)).IsNotEqualTo(Probe(pristine)).Because($"{m.MethodName} is dead");
        }
    }

    [Test]
    public async Task A_shorthand_lambdas_call_is_swapped_as_a_whole_shorthand_lambda()
    {
        // A `_.` body must stay a member chain on the implied `_` (FS3584), so the schema cannot
        // open after the `_.`; it takes the `_.` in, and each arm is a shorthand of its own. A site
        // that ends inside the chain (`TrimStart()` in `_.TrimStart().ToUpper()`) has no such
        // slice and is not offered.
        var r = Snippets.Rewrite("""
            namespace Probe

            open System

            module Shorthand =
                let startsWith (prefix: string) (code: string) : bool =
                    Some code |> Option.exists _.Trim().StartsWith(prefix, StringComparison.InvariantCulture)

                let shouted (xs: string list) : string list = xs |> List.map _.TrimStart().ToUpper()
            """);

        var rec = r.Recovery ?? throw new InvalidOperationException(r.Dump());
        await Assert.That(rec.Kept).IsEqualTo(rec.Collected).Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());

        var swaps = r.Catalog.Where(m => m.Category == "StringMethod").ToList();
        await Assert.That(swaps.Select(m => (m.MethodName, m.To)).ToHashSet()
                .SetEquals([("startsWith", "EndsWith"), ("shouted", "ToLower")]))
            .IsTrue().Because(r.Dump());

        var swap = swaps.Single(m => m.MethodName == "startsWith");
        await Assert.That(swap.Replacement).IsEqualTo("_.Trim().EndsWith(prefix, StringComparison.InvariantCulture)")
            .Because(r.Dump());
        await Assert.That(swap.LineText[(swap.StartColumn - 1)..].StartsWith("_.Trim()", StringComparison.Ordinal))
            .IsTrue().Because($"the catalogued span opens on the `_`:\n{r.Dump()}");

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();
        object?[] args = ["AB", " ABC"];
        await Assert.That(Snippets.Call(mutated, "Probe.Shorthand", "startsWith", args))
            .IsEqualTo(Snippets.Call(pristine, "Probe.Shorthand", "startsWith", args));

        using var _ = new Activation(swap.Id);
        await Assert.That((bool)Snippets.Call(mutated, "Probe.Shorthand", "startsWith", args)!).IsFalse()
            .Because($"the swap never took effect:\n{r.Dump()}");
    }

    [Test]
    public async Task A_whole_span_arm_on_a_shorthand_body_takes_the_underscore_with_it()
    {
        // The no-op and the operand swap replace the WHOLE call, so once the site widens over
        // the `_.` their arms must widen too. Left on the body alone, the string literals inside
        // it split the slice into gaps that each hold only part of the arm, and the arm renders
        // as the original: catalogued, dispatched, and unkillable.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Shorthand =
                let scrub (s: string) : string = s |> _.Trim().Replace("a", "b")
            """);

        var rec = r.Recovery ?? throw new InvalidOperationException(r.Dump());
        await Assert.That(rec.Kept).IsEqualTo(rec.Collected).Because(r.Dump());

        var arms = r.Catalog.Where(m => m.Category is "Unwrap" or "Argument").ToList();
        await Assert.That(arms.Select(m => m.Replacement).ToHashSet()
                .SetEquals(["_.Trim()", "_.Trim().Replace(\"b\", \"a\")"]))
            .IsTrue().Because(r.Dump());

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();
        object?[] args = [" axa "];
        await Assert.That(Snippets.Call(mutated, "Probe.Shorthand", "scrub", args))
            .IsEqualTo(Snippets.Call(pristine, "Probe.Shorthand", "scrub", args));

        foreach (var m in arms)
        {
            using var _ = new Activation(m.Id);
            await Assert.That(Snippets.Call(mutated, "Probe.Shorthand", "scrub", args)).IsEqualTo("axa")
                .Because($"mutant #{m.Id} `{m.Symbol}` never took effect:\n{r.RenderedSnippet()}");
        }
    }

    [Test]
    public async Task A_receiver_that_is_not_the_calls_own_type_drops_without_taking_the_file()
    {
        // The no-op half of row 16 is a whole-span row, so its arm must be type-IDENTICAL to
        // the call it replaces (the tranche-2 law). `String.Replace` and
        // `StringBuilder.Replace` both return their receiver's type, which is what makes the
        // receiver a legal arm — `Regex.Replace(input, replacement)` returns a `string` from a
        // `Regex` receiver and does not.
        //
        // This is the row's designed failure, and the point of the fixture is WHERE it lands:
        // the two arms disagree at the site, so it is an FS0001 on the MUTATED LINE, which the
        // backstop attributes and drops one arm of. It is not the row-13 shape that mis-types
        // what the site PRODUCES and gets blamed on a consumer — so the file keeps every other
        // mutant, including the operand swap at the very same call.
        var r = Snippets.Rewrite("""
            namespace Probe

            open System.Text.RegularExpressions

            module Foreign =
                let scrub (rx: Regex) (input: string) (repl: string) : string = rx.Replace(input, repl)
                let shouted (s: string) : string = s.ToUpper()
            """);

        await Assert.That(r.Catalog.Any(m => m.Category == "Unwrap")).IsFalse().Because(r.Dump());
        await Assert.That(r.Log.Any(l => l.Contains("reverted"))).IsFalse().Because(
            $"an arm mis-typed AT the site is attributable, so the recovery is the arm and never the file:\n{r.Dump()}");

        // The rest of the file stands: the same call keeps its operand swap (both arguments are
        // `string` by `Replace`'s signature, whatever the receiver is) and the row-15 site below
        // it keeps its swap.
        await Assert
            .That(r.Catalog.Any(m => m.Category == "Argument" && m.MethodName == "scrub"))
            .IsTrue()
            .Because(r.Dump());
        await Assert
            .That(r.Catalog.Any(m => m.Category == "StringMethod" && m.MethodName == "shouted"))
            .IsTrue()
            .Because(r.Dump());
    }

    [Test]
    public async Task A_receivers_TEXT_is_what_the_no_op_arm_is_built_from()
    {
        // `h.Inner.Replace(a, b)` has `h` for a receiver EXPRESSION and `h.Inner` for a
        // receiver TEXT — FCS folds the whole dotted chain into one `LongIdent`, so the
        // qualifier is a member access and not the receiver at all. An arm built from the
        // expression would compile and silently drop the `.Inner`, which is the one failure
        // mode no gate catches: the mutant means something the source never said. Both call
        // spellings appear here — the folded `LongIdent` and, for `(h.Inner + "!")`, the
        // `DotGet` FCS reaches for when the receiver is an expression rather than a name.
        var r = Snippets.Rewrite("""
            namespace Probe

            type Holder(value: string) =
                member _.Inner = value

            module Qualified =
                let scrubbed (h: Holder) : string = h.Inner.Replace("a", "b")
                let shouted (h: Holder) : string = (h.Inner + "!").Replace("a", "b")
                let prefixed (h: Holder) : bool = h.Inner.StartsWith("a")
            """);

        var unwrapped = r.Catalog.Where(m => m.Category == "Unwrap").Select(m => m.To).ToHashSet();
        await Assert.That(unwrapped.SetEquals(["h.Inner", "(h.Inner + \"!\")"])).IsTrue().Because(
            $"the no-op arm is the receiver's TEXT, not its expression:\n{r.Dump()}");

        await Assert
            .That(r.Catalog.Any(m => m.Category == "StringMethod" && m.MethodName == "prefixed"))
            .IsTrue()
            .Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }
}
