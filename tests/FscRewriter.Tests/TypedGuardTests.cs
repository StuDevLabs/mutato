namespace FscRewriter.Tests;

/// <summary>
/// #239 — the two typed-tier screens that replace a syntactic approximation with the question
/// it approximates: the exact pinned-result-type test for row 12, and row 11's <c>Seq</c> half.
/// Both are opt-in behind <c>MUTATO_FSHARP_TYPES</c>, both fail CLOSED, and both are pinned
/// here in BOTH directions — a site the exact test admits and a site it must still decline —
/// because a tier whose mistakes are silent no-ops cannot be validated by a count alone.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class TypedGuardTests
{
    /// <summary>MUTATO_FSHARP_TYPES is process-global, so the tier's tests share one lane —
    /// the same string RewriteTests uses, so the two classes share it too.</summary>
    private const string TypedTierGroup = "mutato-typed-tier";

    /// <summary>
    /// Giraffe's <c>HttpStatusCodeHandlers</c> in miniature, and the shape that is 21 of the
    /// 22 sites the syntactic guard screens on that library. <c>fish</c> is monomorphic — both
    /// operands and the result are <c>Handler</c> — so exchanging its operands cannot move the
    /// type of the site, and <c>chained</c>'s inferred signature is the same either way.
    /// <c>compose</c> beside it is the exact opposite and is <c>Middleware.fs</c>'s shape:
    /// <c>&gt;&gt;</c> is generic, the swap regeneralises the binding, and the compiler blames
    /// the call site two lines down — in no mutant's span, so the backstop reverts the file.
    /// Both live in one file on purpose: the screen has to separate them, not the file.
    ///
    /// <c>Handler</c> is <c>int option -&gt; int option</c> rather than <c>int -&gt; int</c>
    /// so that admitting <c>chained</c> also pins the substitution underneath it. <c>option</c>
    /// is a GENERIC abbreviation, and the declaration-based walk this PR replaces strips
    /// <c>int option</c> to the declaration's own <c>Option&lt;'T&gt;</c> — a generic parameter,
    /// which <c>canonicalType</c> declines, which takes <c>&gt;=&gt;</c> out of the swap-safe
    /// index and declines <c>chained</c> with it. A monomorphic abbreviation canonicalises the
    /// same either way and would let that regression back through.
    /// </summary>
    private const string Operators = """
        namespace Probe

        module Compose =
            type Handler = int option -> int option
            let inc: Handler = Option.map (fun x -> x + 1)
            let dbl: Handler = Option.map (fun x -> x * 2)
            let show (x: int option) = string x
            let (>=>) (f: Handler) (g: Handler) : Handler = fun x -> g (f x)
            let chained x = inc >=> x
            let composed f g = f >> g
            let numeric (n: int option) = composed inc dbl n
            let textual (n: int option) = composed inc show n
        """;

    [Test]
    [NotInParallel(TypedTierGroup)]
    public async Task The_exact_pinned_guard_admits_a_monomorphic_operator_and_still_screens_a_generic_one()
    {
        var prior = Environment.GetEnvironmentVariable("MUTATO_FSHARP_TYPES");
        Environment.SetEnvironmentVariable("MUTATO_FSHARP_TYPES", "1");
        try
        {
            var r = Snippets.Rewrite(Operators);

            var composed = r.Catalog.Where(m => m.Category == "Composition").Select(m => m.MethodName).ToHashSet();
            await Assert.That(composed.SetEquals(["chained"])).IsTrue().Because(
                $"`>=>` is `Handler -> Handler -> Handler`, so its operands are exchangeable in an\n" +
                $"unannotated binding; `>>` is generic and must stay screened:\n{r.Dump()}");

            // The whole point of the exactness: nothing reached the backstop, and no file was
            // reverted. An admitted `composed` would show up here rather than as a wrong count.
            await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
            await Assert.That(r.Log.Any(l => l.Contains("phase typecheck"))).IsTrue().Because(
                $"the typed pass must have run — an empty index declines everything and would\n" +
                $"pass the `composed` half by accident:\n{r.Dump()}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUTATO_FSHARP_TYPES", prior);
        }
    }

    [Test]
    [NotInParallel(TypedTierGroup)]
    public async Task Without_the_tier_the_syntactic_guard_screens_both_operators()
    {
        // The fallback, unchanged by #239 and what the corpus is still mutated with by
        // default: with no types in hand the guard cannot tell `>=>` from `>>`, so it declines
        // both — one mutant lost per site, never a file. This is what makes the test above
        // mean something rather than restate the emitter.
        var r = Snippets.Rewrite(Operators);

        await Assert.That(r.Log.Any(l => l.Contains("phase typecheck"))).IsFalse().Because(
            $"no check should run without MUTATO_FSHARP_TYPES:\n{r.Dump()}");
        await Assert.That(r.Catalog.Any(m => m.Category == "Composition")).IsFalse().Because(
            $"the syntactic guard screens every swap in unannotated result position:\n{r.Dump()}");
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    /// <summary>
    /// Row 11's <c>Seq</c> half. The two bindings are the same call to the same stage and
    /// differ only in the SOURCE's type, which is the whole question: <c>Seq.filter p</c> is
    /// <c>seq&lt;'a&gt; -&gt; seq&lt;'a&gt;</c>, so removing it is type-identical over a
    /// <c>seq</c> and a type CHANGE over an array — F# coerces the array into the call, and the
    /// two arms of the schema then come out <c>int[]</c> against <c>seq&lt;int&gt;</c>.
    /// </summary>
    private const string SeqStages = """
        namespace Probe

        module Pipes =
            let overSeq (xs: seq<int>) = xs |> Seq.filter (fun x -> x > 0) |> Seq.length
            let overArray (xs: int[]) = xs |> Seq.filter (fun x -> x > 0) |> Seq.length
            let overList (xs: int list) = xs |> List.filter (fun x -> x > 0) |> List.length
        """;

    [Test]
    [NotInParallel(TypedTierGroup)]
    public async Task Row_11_removes_a_Seq_stage_only_when_the_source_is_already_a_seq()
    {
        var prior = Environment.GetEnvironmentVariable("MUTATO_FSHARP_TYPES");
        Environment.SetEnvironmentVariable("MUTATO_FSHARP_TYPES", "1");
        try
        {
            var r = Snippets.Rewrite(SeqStages);

            var staged = r.Catalog.Where(m => m.Category == "Pipeline").Select(m => m.MethodName).ToHashSet();
            await Assert.That(staged.SetEquals(["overSeq", "overList"])).IsTrue().Because(
                $"a `Seq` stage is removable over a `seq` source and not over an array; the `List`\n" +
                $"stage needs no types at all and is the control:\n{r.Dump()}");

            // Declined at collection. A drop here would mean the screen admitted `overArray`
            // and the backstop cleaned up after it — the exact trade row 11 shipped `List`/
            // `Array`-only to avoid.
            await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
            await Assert.That(r.Log.Any(l => l.Contains("phase typecheck"))).IsTrue().Because(
                $"the typed pass must have run — without it `overSeq` is declined too and the\n" +
                $"`overArray` half passes by accident:\n{r.Dump()}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUTATO_FSHARP_TYPES", prior);
        }
    }

    [Test]
    [NotInParallel(TypedTierGroup)]
    public async Task Without_the_tier_row_11_declines_every_Seq_stage()
    {
        // The default: `Seq` is not in `pipelineStageModules`, so the source's type is
        // unknowable and both bindings are declined. `overList` is the control that says the
        // row itself is still firing.
        var r = Snippets.Rewrite(SeqStages);

        await Assert.That(r.Log.Any(l => l.Contains("phase typecheck"))).IsFalse().Because(
            $"no check should run without MUTATO_FSHARP_TYPES:\n{r.Dump()}");

        var staged = r.Catalog.Where(m => m.Category == "Pipeline").Select(m => m.MethodName).ToHashSet();
        await Assert.That(staged.SetEquals(["overList"])).IsTrue().Because(
            $"only the syntactically-safe `List` stage may be removed with no types:\n{r.Dump()}");
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }
}
