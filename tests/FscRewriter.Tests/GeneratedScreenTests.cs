using System.Text.Json;

namespace FscRewriter.Tests;

/// <summary>
/// #244's acceptance surface: a source carrying a <c>#line</c> directive is generated code, is
/// left unmutated, and — the part the ticket is actually about — costs only ITSELF.
///
/// <para>The field symptom it fixes is a whole-project bail. `Fantomas.FCS` points
/// `FsYaccOutputFolder` at <c>src/Fantomas.FCS/generated/…</c>, which the <c>/obj/</c>,
/// <c>/bin/</c> path heuristic does not catch, so fsyacc's output was mutated like
/// hand-written source. Its 257–3,683 <c>#line</c> directives per file then make the compiler
/// report every error in the region at the <c>.fsy</c>'s coordinates, blame can attribute
/// none of them, and one guilty candidate in one generated file cost all 8,514 of that
/// project's mutants.</para>
///
/// <para>Both dispositions of the ticket are represented here: the screen (default) and the
/// pre-screen behaviour behind <c>MUTATO_FSHARP_MUTATE_GENERATED=1</c>. The pair is the
/// evidence — a fixture that only asserted "the generated file has no mutants" would pass just
/// as well against a snippet that never had any.</para>
/// </summary>
/// <remarks>
/// The A/B below needs the typed tier OFF, for the reason <see cref="BlameFrontRunTests"/>
/// documents at length: its guilty arm is `+` between two string-typed variables, which is
/// exactly the site the typed screen removes at COLLECTION, so a concurrent test holding the
/// process-global <c>MUTATO_FSHARP_TYPES</c> at 1 would leave nothing to bail on — and
/// <see cref="Snippets.RunWrapper"/> inherits the variable into the child. Hence the same lane
/// <c>RewriteTests</c>, <c>TypedGuardTests</c> and <c>BlameFrontRunTests</c> share.
/// </remarks>
[NotInParallel(TypedTierGroup)]
public class GeneratedScreenTests
{
    private const string TypedTierGroup = "mutato-typed-tier";

    // fsyacc's two directive shapes, verbatim in form: one naming the grammar it was compiled
    // from, one naming this file to close the action block. The second is the dangerous one —
    // the path resolves to a file that IS mutated, so remapped coordinates look attributable.
    //
    // The guilty candidate is the corpus's standing backstop shape (`+` between two
    // string-typed variables), so with the screen off this file's one arm is what bails the
    // project — exactly the way one action block bails Fantomas.FCS.
    private const string GeneratedSource = """
        namespace Probe

        module Gen =
        # 1 "grammar.fsy"
            let join (a: string) (b: string) =
                let s = a + b
                s.Length
        # 8 "Gen.fs"
            let arity = 2
        """;

    // Hand-written, sound, and in the same compilation: what the bail used to take with it.
    private const string HandWritten = """
        namespace Probe

        module P =
            let pick (a: int) (b: int) = if a > b then a + 1 else b - 1
        """;

    [Test]
    public async Task A_generated_file_is_left_unmutated_and_the_rest_of_the_project_survives()
    {
        var r = Snippets.Rewrite(HandWritten, extraSources: ("Gen.fs", GeneratedSource));

        await Assert.That(r.Log.Any(l => l.Contains("generated, left unmutated") && l.Contains("Gen.fs")))
            .IsTrue().Because($"the directive-bearing file was mutated anyway:\n{r.Dump()}");

        // The ticket's acceptance, and the reason the screen is a screen: the project reports a
        // mutant count instead of bailing, and every mutant in it comes from the hand-written
        // file. `pick` carries a comparison pair and two arithmetic arms.
        var recovery = r.Recovery ?? throw new InvalidOperationException(r.Dump());
        await Assert.That(recovery.Outcome).IsEqualTo("ok").Because(r.Dump());
        await Assert.That(r.Catalog).IsNotEmpty().Because(r.Dump());
        await Assert.That(r.Catalog.Select(m => Path.GetFileName(m.File)).Distinct())
            .IsEquivalentTo(["Snippet.fs"]).Because(r.Dump());

        // …and nothing was lost on the way: a screen that ALSO dropped arms downstream would
        // mean the file was collected after all.
        await Assert.That(recovery.Collected).IsEqualTo(recovery.Kept).Because(r.Dump());
        await Assert.That(r.Log.Any(Snippets.IsGateDrop)).IsFalse().Because(r.Dump());
    }

    /// <summary>
    /// The other half of the A/B, through the wrapper BINARY so the switch is a real switch:
    /// with the screen off, the same two files reproduce #244 — the generated file's one arm
    /// reaches the compiler, its diagnostic comes back at the grammar's coordinates, and the
    /// project bails to pass-through with the hand-written file's mutants going down with it.
    ///
    /// <para><c>MUTATO_FSHARP_NO_BISECT=1</c> rides along because #237 changed what happens
    /// next: the recovery bisect narrows this exact diagnostic to the one generated arm and
    /// ships the other four (<c>RecoveryBisectTests</c> asserts that side). So the BAIL half
    /// of #244's evidence — the blast radius that justified screening the file rather than
    /// the arm — is now only reachable with the bisect off. What the screen still buys with
    /// it on is the OTHER half of #244, the self-naming directive whose remapped coordinates
    /// look attributable and are not.</para>
    /// </summary>
    [Test]
    public async Task With_the_screen_off_one_generated_arm_still_bails_the_whole_project()
    {
        var r = Snippets.RunWrapper(HandWritten,
            extraEnv: new Dictionary<string, string>
            {
                ["MUTATO_FSHARP_MUTATE_GENERATED"] = "1",
                ["MUTATO_FSHARP_NO_BISECT"] = "1",
            },
            extraSources: ("Gen.fs", GeneratedSource));
        var dump = string.Join("\n", r.Log) + "\n" + r.Output;

        await Assert.That(r.Log.Any(l => l.Contains("WARN mutating a generated file"))).IsTrue()
            .Because($"the switch did not reach the screen:\n{dump}");
        await Assert.That(r.Log.Any(l => l.Contains("BAIL to pass-through"))).IsTrue().Because(
            $"#244's symptom did not reproduce, so the screen above is not what fixed it:\n{dump}");

        // The blast radius is the claim: the hand-written file never had a bad arm and loses
        // every mutant anyway.
        await Assert.That(r.Catalog).IsEmpty().Because(dump);
        var recovery = r.Recovery ?? throw new InvalidOperationException(dump);
        await Assert.That(recovery.Outcome).IsEqualTo("bail").Because(dump);
        await Assert.That(recovery.Collected).IsGreaterThan(0).Because(dump);

        // The compile still succeeds — fail-open is the one thing a bail must never break.
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(dump);
    }

    /// <summary>
    /// A directive is only a directive at the head of a line and outside a string: a snippet
    /// that merely CONTAINS the text keeps its mutants. Without this the screen would read
    /// every markdown-in-a-docstring file as generated code.
    /// </summary>
    [Test]
    public async Task A_hash_number_inside_a_string_literal_is_not_a_directive()
    {
        var r = Snippets.Rewrite(""""
            namespace Probe

            module P =
                let template = """
            # 1 "not-a-directive.fsy"
            """

                let pick (a: int) (b: int) = if a > b then a + 1 else b - 1
            """");

        await Assert.That(r.Log.Any(l => l.Contains("generated, left unmutated"))).IsFalse()
            .Because($"a `# 1` inside a triple-quoted string was read as a directive:\n{r.Dump()}");
        await Assert.That(r.Catalog).IsNotEmpty().Because(r.Dump());
    }

    /// <summary>
    /// The same claim inside a <c>(* … *)</c> block, and NOT the same code path (PR #272 review).
    /// The re-indent screen's lex runs with <c>SkipTrivia</c>, under which a block comment's
    /// interior emits no tokens at all — so the span the string case is excluded by does not
    /// exist here, and the screen needs the colouring tokenizer to see it. A commented-out
    /// generated header, or a grammar quoted in a doc comment, would otherwise cost the file
    /// every mutant it has.
    /// </summary>
    [Test]
    public async Task A_hash_number_inside_a_block_comment_is_not_a_directive()
    {
        var r = Snippets.Rewrite("""
            namespace Probe

            module P =
            (*
            # 1 "not-a-directive.fsy"
            *)
                let pick (a: int) (b: int) = if a > b then a + 1 else b - 1
            """);

        await Assert.That(r.Log.Any(l => l.Contains("generated, left unmutated"))).IsFalse()
            .Because($"a `# 1` inside a block comment was read as a directive:\n{r.Dump()}");
        await Assert.That(r.Catalog).IsNotEmpty().Because(r.Dump());
    }
}
