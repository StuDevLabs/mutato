using System.Text.Json;
using Mutato;

namespace FscRewriter.Tests;

/// <summary>
/// A source carrying a <c>#line</c> directive is generated code, is left unmutated, and —
/// the part that matters — costs only ITSELF.
///
/// <para>fsyacc output written outside <c>/obj/</c> and <c>/bin/</c> escapes the path
/// heuristic. Its <c>#line</c> directives make the compiler report every error at the
/// <c>.fsy</c>'s coordinates, blame can attribute none of them, and one guilty candidate in
/// one generated file would cost the whole project's mutants.</para>
///
/// <para>Both dispositions are represented here: the screen (default) and the unscreened
/// behaviour behind <c>MUTATO_FSHARP_MUTATE_GENERATED=1</c>. The pair is the
/// evidence — a fixture that only asserted "the generated file has no mutants" would pass just
/// as well against a snippet that never had any.</para>
/// </summary>
/// <remarks>
/// The pair below needs the typed tier OFF, for the reason <see cref="BlameFrontRunTests"/>
/// documents at length: its guilty arm is `+` between two string-typed variables, which is
/// exactly the site the typed screen removes at COLLECTION. The
/// tier is a <see cref="Snippets.Rewrite"/> parameter and never this process's environment,
/// so no concurrent test can switch it on in the child <see cref="Snippets.RunWrapper"/>
/// launches, and the class needs no lane of its own.
/// </remarks>
public class GeneratedScreenTests
{
    // fsyacc's two directive shapes, verbatim in form: one naming the grammar it was compiled
    // from, one naming this file to close the action block. The second is the dangerous one —
    // the path resolves to a file that IS mutated, so remapped coordinates look attributable.
    //
    // The guilty candidate is the corpus's standing backstop shape (`+` between two
    // string-typed variables), so with the screen off this file's one arm is what bails the
    // project — exactly the way one grammar action block can.
    private const string GeneratedSource = """
        namespace Probe

        module Gen =
        # 1 "grammar.fsy"
            let join (a: string) (b: string) =
                let s = a.Trim() + b.Trim()
                s.Length
        # 8 "Gen.fs"
            let arity = 2
        """;

    // Hand-written, sound, and in the same compilation: what a bail would take with it.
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

        // The reason the screen is a screen: the project reports a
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
    /// The other half of the pair, through the wrapper BINARY so the switch is a real switch:
    /// with the screen off, the same two files reproduce the bail — the generated file's one arm
    /// reaches the compiler, its diagnostic comes back at the grammar's coordinates, and the
    /// project bails to pass-through with the hand-written file's mutants going down with it.
    ///
    /// <para><c>MUTATO_FSHARP_NO_BISECT=1</c> rides along because the recovery bisect
    /// narrows this exact diagnostic to the one generated arm and ships the other four
    /// (<c>RecoveryBisectTests</c> asserts that side), so the bail — the blast radius that
    /// justifies screening the file rather than the arm — is only reachable with the bisect
    /// off. With it on, the screen still catches the self-naming directive whose remapped
    /// coordinates look attributable and are not.</para>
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
    /// The same claim inside a <c>(* … *)</c> block, and NOT the same code path.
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

    // A tool's checked-in output: no line directive, only a header that says what wrote it.
    private const string HeaderGenerated = """
        //------------------------------------------------------------------------------
        //        This code was generated by a tool.
        //        Changes to this file will be lost when the code is regenerated.
        //------------------------------------------------------------------------------
        namespace Probe

        module Gen =
            let pick (a: int) (b: int) = if a > b then a + 1 else b - 1
        """;

    [Test]
    public async Task A_file_whose_header_says_it_is_generated_is_left_unmutated_and_recorded()
    {
        var r = Snippets.Collect(HandWritten, extraSources: ("Gen.fs", HeaderGenerated));

        await Assert.That(r.Catalog.Select(m => Path.GetFileName(m.File)).Distinct())
            .IsEquivalentTo(["Snippet.fs"]).Because(r.Dump());
        // The sidecar the CLI reads for the run summary and the --include-generated hint: one of two sources.
        var skip = GeneratedSources.Read(Path.Combine(r.Dir, "catalog.json"));
        await Assert
            .That(skip.Files.Select(f => Path.GetFileName(f) ?? ""))
            .IsEquivalentTo(["Gen.fs"])
            .Because(r.Dump());
        await Assert.That(skip.Sources).IsEqualTo(2).Because(r.Dump());
    }

    [Test]
    public async Task A_generated_header_in_an_fsharp_block_comment_is_read()
    {
        const string blockHeader = """
            (*
               This file is automatically generated. Do not edit.
            *)
            namespace Probe

            module Gen =
                let pick (a: int) (b: int) = if a > b then a + 1 else b - 1
            """;

        var r = Snippets.Collect(HandWritten, extraSources: ("Gen.fs", blockHeader));

        await Assert.That(r.Catalog.Select(m => Path.GetFileName(m.File)).Distinct())
            .IsEquivalentTo(["Snippet.fs"]).Because(r.Dump());
    }

    [Test]
    public async Task Include_generated_mutates_a_header_generated_file()
    {
        var r = Snippets.Collect(HandWritten, includeGenerated: true, extraSources: ("Gen.fs", HeaderGenerated));

        await Assert.That(r.Catalog.Select(m => Path.GetFileName(m.File)).Distinct())
            .IsEquivalentTo(["Gen.fs", "Snippet.fs"]).Because(r.Dump());
        await Assert.That(GeneratedSources.Read(Path.Combine(r.Dir, "catalog.json")).Files).IsEmpty();
    }

    [Test]
    public async Task A_header_that_only_mentions_generation_is_hand_written()
    {
        const string described = """
            // Helpers the code generator calls. Generated output lives elsewhere.
            namespace Probe

            module Gen =
                let pick (a: int) (b: int) = if a > b then a + 1 else b - 1
            """;

        var r = Snippets.Collect(HandWritten, extraSources: ("Gen.fs", described));

        await Assert.That(r.Catalog.Select(m => Path.GetFileName(m.File)).Distinct())
            .IsEquivalentTo(["Gen.fs", "Snippet.fs"]).Because(r.Dump());
    }
}
