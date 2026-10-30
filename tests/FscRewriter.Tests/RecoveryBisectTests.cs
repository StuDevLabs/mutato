using System.Text.Json;
using System.Text.RegularExpressions;

namespace FscRewriter.Tests;

/// <summary>
/// #237's acceptance surface: an error the blame loop cannot pin on any recorded span no
/// longer costs the whole file or the whole project. The bisect removes halves of the live
/// arm set and re-asks, so the answer comes from the compiler rather than from a theory of
/// blame — #204's decision, and the only one of its candidates with a statable cost.
///
/// <para>Both scopes are here. FILE scope is entered when removing the blamed file's arms
/// makes the project check clean, which is what proves the culprit is in there; PROJECT
/// scope is what replaces the pass-through bail, and it is where an error blamed in a file
/// with no mutants at all lands. Each fixture asserts the SCOPE the log names as well as the
/// outcome, because the two produce the same catalog on a one-culprit snippet and only the
/// scope line says which route was taken.</para>
/// </summary>
/// <remarks>
/// <para>Every snippet here manufactures its unattributable error with a <c>#line</c>
/// directive, which is the suite's established instrument for "a diagnostic at coordinates
/// no span covers" (see <see cref="BlameFrontRunTests"/>). The field instances are not
/// reducible to a snippet — Fantomas.Core's are a generic binding whose swap moves its
/// inferred signature and is blamed at a consumer four files away — but the recovery path
/// cannot tell the two apart: all it ever sees is a diagnostic it cannot attribute.</para>
///
/// <para>A directive-bearing file is generated code by default (#244), so these run through
/// the wrapper BINARY under <c>MUTATO_FSHARP_MUTATE_GENERATED=1</c>. That also keeps the
/// typed tier's process-global out of this suite — the guilty arm below is `+` between two
/// string-typed variables, which the typed screen removes at COLLECTION.</para>
/// </remarks>
public class RecoveryBisectTests
{
    private static Dictionary<string, string> MutateGenerated =>
        new() { ["MUTATO_FSHARP_MUTATE_GENERATED"] = "1" };

    private static Dictionary<string, string> NoBisect =>
        new() { ["MUTATO_FSHARP_MUTATE_GENERATED"] = "1", ["MUTATO_FSHARP_NO_BISECT"] = "1" };

    // Innocent, in the same compilation, and compiled FIRST. Two jobs: it is what a
    // whole-project bail used to take down with the guilty file, and — because it holds live
    // arms of its own — it is what makes FILE scope narrower than PROJECT scope here. Without
    // it the two scopes would be the same set and the log line would prove nothing.
    private const string Innocent = """
        namespace Probe

        module Lib =
            let scale (n: int) = if n > 3 then n * 2 else n / 2
        """;

    // The header is padding with a purpose. The directive below resets the compiler's line
    // count to 1, so the diagnostic on the mutated `x + y` is reported against LINE 1 of this
    // file at a column the schema gave it — and `offsetAt` does not clamp to the end of a
    // line, so that offset resolves somewhere in this prose. It has to land in text no span
    // covers, or the fixture would be testing mis-attribution rather than non-attribution.
    // Everything mutable lives in `module P`, far below.
    private const string OneCulprit = """
        namespace Probe

        // A header wide enough that a line-1 offset with a schema-sized column cannot reach
        // the module below it. This is the same trick `BlameFrontRunTests.BlamedSource` runs
        // and for the same reason: "a line no span covers" has to be a property of the
        // fixture rather than a hope about where a column happens to land.

        module P =
            let a (n: int) = if n > 0 then n + 1 else n - 1
            let b (n: int) = if n > 5 then n * 2 else n / 2

            let join (x: string) (y: string) =
        # 1 "$DIR$/Snippet.fs"
                let s = x + y
                s.Length
        """;

    // Two guilty sites, each redirected to line 1, so neither half of a split is clean on its
    // own and the bisect has to recurse into BOTH. Independent culprits are the normal case
    // rather than a pathology — that is what "40 errors, of which 4 were attributable" looks
    // like on Fantomas.Core.
    private const string TwoCulprits = """
        namespace Probe

        // A header wide enough that a line-1 offset with a schema-sized column cannot reach
        // the module below it. This is the same trick `BlameFrontRunTests.BlamedSource` runs
        // and for the same reason: "a line no span covers" has to be a property of the
        // fixture rather than a hope about where a column happens to land.

        module P =
            let a (n: int) = if n > 0 then n + 1 else n - 1
            let b (n: int) = if n > 5 then n * 2 else n / 2

            let join (x: string) (y: string) =
        # 1 "$DIR$/Snippet.fs"
                let s = x + y
                s.Length

            let concat (x: string) (y: string) =
        # 1 "$DIR$/Snippet.fs"
                let s = x + y
                s.Length
        """;

    // fsyacc's grammar-naming directive: the path is not in the compilation at all, so the
    // error is blamed on a file the loop has never heard of. That is the PROJECT-scope case —
    // the one #204 named after T2a's row-14 `FS0193`, blamed in a `Core.fs` holding no
    // mutants — and the one that used to bail the whole run to pass-through.
    private const string BlamedOutsideTheProject = """
        namespace Probe

        module Gen =
        # 1 "grammar.fsy"
            let join (a: string) (b: string) =
                let s = a + b
                s.Length
        # 8 "Gen.fs"
            let arity = 2
        """;

    private const string HandWritten = """
        namespace Probe

        module P =
            let pick (a: int) (b: int) = if a > b then a + 1 else b - 1
        """;

    /// <summary>
    /// <paramref name="culprits"/> independent guilty sites, INTERLEAVED with sound ones. A
    /// single-culprit narrowing costs ~2·log2(n) passes, so enough of them cost several times
    /// a budget sized against one or two — which is the point: the exhaustion exit has to be
    /// a degradation rather than a cliff.
    ///
    /// <para>The interleaving is what makes this hard rather than merely long, and it is why
    /// the count is a parameter rather than a hand-written block. Guilty arms and nothing else
    /// is the EASY case: every half of every split is guilty, so the bisect convicts the lot
    /// in ~2n passes and never comes near its budget (measured: ten culprits alone, 18 passes;
    /// the same ten spread through fifty arms, 48). Guilt spread thinly through innocent arms
    /// is the shape that costs, and it is the shape a real file has.</para>
    /// </summary>
    private static string Interleaved(int culprits) =>
        """
        namespace Probe

        // A header wide enough that a line-1 offset with a schema-sized column cannot reach
        // the module below it. This is the same trick `BlameFrontRunTests.BlamedSource` runs
        // and for the same reason: "a line no span covers" has to be a property of the
        // fixture rather than a hope about where a column happens to land.

        module P =

        """
        + string.Join("\n", Enumerable.Range(0, culprits).Select(i => $"""
                let g{i} (n: int) = if n > {i} then n * {i + 2} else n / {i + 2}
                let j{i} (x: string) (y: string) =
        # 1 "$DIR$/Snippet.fs"
                    let s = x + y
                    s.Length

        """));

    private static IReadOnlyList<FsMutant> Parse(string catalog) =>
        catalog == "" ? [] : JsonSerializer.Deserialize<List<FsMutant>>(catalog)!;

    private static string Dump(
        (int ExitCode, string Output, IReadOnlyList<string> Log, string Catalog, FsRecovery? Recovery) r) =>
        string.Join("\n", r.Log) + "\n" + r.Output;

    [Test]
    public async Task One_culprit_costs_one_arm_and_the_scope_is_the_file()
    {
        var r = Snippets.RunWrapper(OneCulprit, extraEnv: MutateGenerated,
            extraSources: ("Lib.fs", Innocent));
        var dump = Dump(r);
        var rec = r.Recovery ?? throw new InvalidOperationException(dump);

        // The scope line is the fixture's real assertion. A one-culprit snippet produces the
        // same catalog through either scope, so only the log says whether the loop proved the
        // culprit was in this file or fell back to bisecting the whole project.
        var scope = r.Log.FirstOrDefault(l => l.Contains("blame front-run bisect"));
        await Assert.That(scope).IsNotNull().Because($"the bisect never ran:\n{dump}");
        await Assert.That(scope!).Contains("bisect (file ").Because(
            $"the blamed file's arms were not shown to be the culprit:\n{dump}");
        await Assert.That(scope!).Contains("Snippet.fs").Because(dump);

        // …and what it cost: ONE arm, no revert, and the file keeps the rest.
        await Assert.That(rec.Outcome).IsEqualTo("ok").Because(dump);
        await Assert.That(rec.Collected - rec.Kept).IsEqualTo(1).Because(dump);
        await Assert.That(rec.Files.SelectMany(f => f.Losses).Any(l => l.Reverted)).IsFalse()
            .Because($"the recovery reverted a file it was supposed to narrow:\n{dump}");

        var kept = Parse(r.Catalog);
        await Assert.That(kept.Select(m => Path.GetFileName(m.File)).Distinct().Order())
            .IsEquivalentTo(["Lib.fs", "Snippet.fs"]).Because(
                $"a whole file went down with one arm:\n{dump}");
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(dump);
    }

    [Test]
    public async Task Two_independent_culprits_in_one_file_are_both_found()
    {
        var r = Snippets.RunWrapper(TwoCulprits, extraEnv: MutateGenerated,
            extraSources: ("Lib.fs", Innocent));
        var dump = Dump(r);
        var rec = r.Recovery ?? throw new InvalidOperationException(dump);

        await Assert.That(rec.Outcome).IsEqualTo("ok").Because(dump);
        await Assert.That(rec.Collected - rec.Kept).IsEqualTo(2).Because(
            $"the bisect stopped at the first culprit, or took bystanders with it:\n{dump}");
        await Assert.That(rec.Files.SelectMany(f => f.Losses).Any(l => l.Reverted)).IsFalse()
            .Because(dump);
        await Assert.That(Parse(r.Catalog).Select(m => Path.GetFileName(m.File)).Distinct().Order())
            .IsEquivalentTo(["Lib.fs", "Snippet.fs"]).Because(dump);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(dump);
    }

    [Test]
    public async Task An_error_blamed_outside_the_project_narrows_instead_of_bailing()
    {
        var r = Snippets.RunWrapper(HandWritten, extraEnv: MutateGenerated,
            extraSources: ("Gen.fs", BlamedOutsideTheProject));
        var dump = Dump(r);
        var rec = r.Recovery ?? throw new InvalidOperationException(dump);

        // The bail is gone, and the scope is the one that replaces it: nothing in the
        // compilation is named `grammar.fsy`, so there is no file whose arms can be shown
        // guilty and the whole live set is the suspect list.
        await Assert.That(r.Log.Any(l => l.Contains("BAIL to pass-through"))).IsFalse().Because(dump);
        var scope = r.Log.FirstOrDefault(l => l.Contains("blame front-run bisect"));
        await Assert.That(scope).IsNotNull().Because($"the bisect never ran:\n{dump}");
        await Assert.That(scope!).Contains("bisect (project)").Because(dump);

        await Assert.That(rec.Outcome).IsEqualTo("ok").Because(dump);
        await Assert.That(rec.Collected - rec.Kept).IsEqualTo(1).Because(dump);

        // The blast radius was the whole claim of #244's bail fixture: the hand-written file
        // never had a bad arm and lost every mutant anyway. It keeps them now.
        await Assert.That(Parse(r.Catalog).Any(m => Path.GetFileName(m.File) == "Snippet.fs"))
            .IsTrue().Because($"the innocent file still went down with the guilty arm:\n{dump}");
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(dump);
    }

    [Test]
    public async Task Budget_exhaustion_drops_the_block_under_suspicion_rather_than_bailing()
    {
        var r = Snippets.RunWrapper(Interleaved(24), extraEnv: MutateGenerated,
            extraSources: ("Lib.fs", Innocent));
        var dump = Dump(r);
        var rec = r.Recovery ?? throw new InvalidOperationException(dump);

        await Assert.That(r.Log.Any(l => l.Contains("pass budget") && l.Contains("exhausted")))
            .IsTrue().Because($"ten independent culprits did not exhaust the budget:\n{dump}");

        // #204's rule, and the difference between a degradation and a cliff: running out of
        // passes drops the block still under SUSPICION, then re-checks — it does not fall
        // back to the maximal move the whole mechanism exists to avoid.
        await Assert.That(r.Log.Any(l => l.Contains("BAIL to pass-through"))).IsFalse().Because(dump);
        await Assert.That(rec.Outcome).IsEqualTo("ok").Because(dump);
        await Assert.That(rec.Files.SelectMany(f => f.Losses).Any(l => l.Reason == "budget-exhausted"))
            .IsTrue().Because(
                $"the loss was booked under the stronger reason than the evidence supports:\n{dump}");

        // The block is bounded by the scope it was bisecting, so the innocent file keeps
        // every mutant it collected.
        var lib = rec.For("Lib.fs");
        await Assert.That(lib.Kept).IsEqualTo(lib.Collected).Because(dump);
        await Assert.That(lib.Kept).IsGreaterThan(0).Because(dump);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(dump);
    }

    /// <summary>
    /// The A/B the mechanism has to survive, and the shape every switch in this front-end
    /// takes: with the bisect off the same snippet takes the pre-#237 maximal move, so the
    /// pair is evidence rather than a fixture asserting its own default.
    /// </summary>
    [Test]
    public async Task The_off_switch_reproduces_the_maximal_move()
    {
        var on = Snippets.RunWrapper(OneCulprit, extraEnv: MutateGenerated,
            extraSources: ("Lib.fs", Innocent));
        var off = Snippets.RunWrapper(OneCulprit, extraEnv: NoBisect,
            extraSources: ("Lib.fs", Innocent));

        await Assert.That(on.ExitCode).IsEqualTo(0).Because(Dump(on));
        await Assert.That(off.ExitCode).IsEqualTo(0).Because(Dump(off));

        var onRec = on.Recovery ?? throw new InvalidOperationException(Dump(on));
        var offRec = off.Recovery ?? throw new InvalidOperationException(Dump(off));

        // Off: the front-run stands down all-or-nothing and the probe behind it BAILS THE
        // WHOLE PROJECT — and which of the two maximal moves it takes is itself a finding.
        // The two blame loops match a diagnostic's file by different keys: the front-run
        // reads ORIGINAL paths (its snapshot serves mutated text by version, #210), while the
        // probe matches the RELOCATED copy under `obj/mutato/…`. A `#line` naming the original
        // therefore reads as "unattributable in Snippet.fs" in process and as "error outside
        // mutated files" out of it — so the innocent `Lib.fs` went down too, which is the
        // blast radius the bisect exists to stop.
        await Assert.That(off.Log.Any(l => l.Contains("blame front-run handed over"))).IsTrue()
            .Because(Dump(off));
        await Assert.That(off.Log.Any(l => l.Contains("BAIL to pass-through"))).IsTrue()
            .Because(Dump(off));
        await Assert.That(offRec.Outcome).IsEqualTo("bail").Because(Dump(off));
        await Assert.That(Parse(off.Catalog)).IsEmpty().Because(Dump(off));

        // On: one arm, same run, same tree.
        await Assert.That(onRec.Kept).IsGreaterThan(offRec.Kept).Because(
            $"the bisect recovered nothing over the maximal move:\n{Dump(on)}\n---\n{Dump(off)}");
        await Assert.That(onRec.Collected).IsEqualTo(offRec.Collected).Because(
            $"the two runs did not collect the same candidates:\n{Dump(on)}\n---\n{Dump(off)}");
        await Assert.That(onRec.Collected - onRec.Kept).IsEqualTo(1).Because(Dump(on));
    }

    /// <summary>
    /// The pass counter has to be honest, because it is the only thing that prices the
    /// mechanism on a real target — #237's acceptance asks for the measured pass count and
    /// wall delta, and a bisect that under-reported its own passes would make that number a
    /// fiction. A one-culprit narrowing over a known-clean remainder needs no confirming
    /// pass at all, which is the cheapest the routine can ever be.
    /// </summary>
    [Test]
    public async Task The_bisect_reports_the_passes_it_spent()
    {
        var r = Snippets.RunWrapper(OneCulprit, extraEnv: MutateGenerated,
            extraSources: ("Lib.fs", Innocent));
        var dump = Dump(r);

        var scope = r.Log.FirstOrDefault(l => l.Contains("blame front-run bisect"))
            ?? throw new InvalidOperationException(dump);
        var m = Regex.Match(scope, @"(\d+) of (\d+) live arm\(s\) implicated in (\d+) pass\(es\)");
        await Assert.That(m.Success).IsTrue().Because(dump);
        await Assert.That(int.Parse(m.Groups[1].Value)).IsEqualTo(1).Because(dump);
        await Assert.That(int.Parse(m.Groups[2].Value)).IsGreaterThan(1).Because(
            $"the file held only the guilty arm, so nothing was narrowed:\n{dump}");

        // The phase line counts every check the loop spent — attribution rounds, the scope
        // preconditions and the bisect's own passes — so it is never smaller than the bisect's.
        var phase = r.Log.FirstOrDefault(l => l.Contains("phase blame front-run"))
            ?? throw new InvalidOperationException(dump);
        var checks = Regex.Match(phase, @"(\d+) check\(s\)");
        await Assert.That(checks.Success).IsTrue().Because(dump);
        await Assert.That(int.Parse(checks.Groups[1].Value))
            .IsGreaterThanOrEqualTo(int.Parse(m.Groups[3].Value)).Because(dump);
        await Assert.That(phase).Contains("1 bisect(s)").Because(dump);
    }
}
