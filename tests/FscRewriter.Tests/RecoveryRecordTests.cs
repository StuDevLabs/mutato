namespace FscRewriter.Tests;

/// <summary>
/// #238's acceptance surface: a run leaves a trace of the candidates it lost.
///
/// <para>The catalog is a flat array of SURVIVING mutants, so until now everything the
/// recovery paths threw away left no record but a line in build output — which made the
/// F# score unqualified. <c>883 mutants … 74.7%</c> reads as a statement about
/// Fantomas.Core when it is one about the 42.1% of it that survived instrumentation —
/// 873 of 2,076 candidates kept, which is what the acceptance run of this record read.</para>
///
/// <para>Each fixture asserts on the SIDECAR, not on the log text: the point of the ticket
/// is that the numbers reach a consumer, and a `say` line reaches nobody. The per-file rows
/// are checked against the catalog they claim to explain — collected minus lost has to BE
/// what shipped, or the record is just a second opinion.</para>
/// </summary>
public class RecoveryRecordTests
{
    // Nothing here can trip either gate: two relational sites, single-line, int-typed.
    private const string Clean = """
        namespace Probe

        module P =
            let ok (a: int) (b: int) = a > 0 && b > 0
        """;

    // The parse-gate narrowing fixture from #236, reused because its arithmetic is already
    // pinned: 7 arms kept, 2 dropped, one file, no revert.
    private const string ParseGateNarrows = """
        namespace Probe

        module P =
            let innocent (a: int) (b: int) =
                (a > 0
                 && b > 0)

            let guilty (xs: int[]) (n: int) =
                if (xs
                    |> Array.length) > 0 then match n with
                                              | 0 -> 1
                                              | _ -> 2
                else 3
        """;

    // The same offside break with nothing innocent beside it: the narrowing implicates
    // every arm in the file, so the gate's verdict IS the file. Kept goes to zero and the
    // loss is marked as a revert, which is the row that matters — a revert's blast radius
    // is the file, and on Fantomas.Core that is 4,121 lines at a time.
    private const string ParseGateRevertsWholeFile = """
        namespace Probe

        module P =
            let g (n: int) =
                if n > 0 then match n with
                              | 0 -> 1
                              | _ -> 2
                else 3
        """;

    // The corpus's one standing backstop shape: `+` between two string-typed VARIABLES is
    // collected as Arithmetic (untyped collection cannot see the operands' type), and the
    // arms that are not `+` do not exist on string. fsc blames each on the mutated line, so
    // they drop an ARM at a time and the file survives.
    private const string BackstopDropsArms = """
        namespace Probe

        module P =
            let join (a: string) (b: string) =
                let s = a + b
                s.Length
        """;

    // #244's mechanism in six lines: a `#line` directive makes fsc blame a file that is not
    // in the compilation at all, so the backstop can attribute the error to no mutant and
    // fails open — the whole project forwards unmutated. That is the case the record exists
    // for most, because a bail writes NO catalog and used to be byte-identical on disk to a
    // project that genuinely had nothing to mutate.
    //
    // A directive-bearing file is GENERATED CODE by default now (#244's screen), so nothing
    // in it is mutated and there is nothing to bail over. The switch below puts the pre-screen
    // behaviour back, because the bail is a fail-open backstop for shapes nobody enumerated —
    // it has to keep working whether or not today's engine can still reach it. Run through the
    // wrapper BINARY so the switch is a real environment switch rather than a process-global
    // this suite would have to serialise around.
    private const string BailsOnAnUnattributableError = """
        namespace Probe

        module P =
            let join (a: string) (b: string) =
        # 1 "phantom.fs"
                let s = a + b
                s.Length
        """;

    [Test]
    public async Task A_bail_says_so_and_is_not_an_empty_project()
    {
        // Two switches, one reason: the bail is a fail-open backstop for shapes nobody
        // enumerated, and both of the engine's later fixes moved today's engine off the path
        // to it — #244's screen leaves a directive-bearing file unmutated, and #237's
        // recovery bisect narrows an unattributable error to its arm instead of abandoning
        // the project. The record's bail branch still has to be exercised.
        var r = Snippets.RunWrapper(BailsOnAnUnattributableError,
            extraEnv: new Dictionary<string, string>
            {
                ["MUTATO_FSHARP_MUTATE_GENERATED"] = "1",
                ["MUTATO_FSHARP_NO_BISECT"] = "1",
            });
        var dump = string.Join("\n", r.Log) + "\n" + r.Output;
        var rec = r.Recovery ?? throw new InvalidOperationException(dump);

        // The two things a consumer has to be able to tell apart, and the only difference
        // on disk before this record existed was a file that was missing either way.
        await Assert.That(r.Catalog).IsEmpty().Because(dump);
        await Assert.That(rec.Outcome).IsEqualTo("bail").Because(dump);
        await Assert.That(rec.Reason).IsNotEmpty().Because(dump);
        await Assert.That(rec.Kept).IsEqualTo(0).Because(dump);

        // A bail is NOT "there was nothing to mutate": the candidates were collected and
        // then abandoned, and the count is what says so.
        await Assert.That(rec.Collected).IsGreaterThan(0).Because(dump);
    }

    /// <summary>#853: the wrapper failing in itself (SageTUI: out of memory while rendering) compiled the original
    /// sources and left no catalog and no record, so the CLI could only guess, and guessed "skipped as up to date". It
    /// is a bail like any other, said in the record, as csc-mutato already does; the catalog an earlier step wrote goes
    /// with it, since the assembly built is the original.</summary>
    [Test]
    public async Task A_wrapper_failure_is_a_bail_with_its_reason()
    {
        var r = Snippets.RunWrapper(Clean,
            extraEnv: new Dictionary<string, string> { ["MUTATO_FAULT_BAIL"] = "throw" });
        var dump = string.Join("\n", r.Log) + "\n" + r.Output;
        var rec = r.Recovery ?? throw new InvalidOperationException(dump);

        await Assert.That(r.ExitCode).IsEqualTo(0).Because(dump);
        await Assert.That(r.Catalog).IsEmpty().Because(dump);
        await Assert.That(rec.Outcome).IsEqualTo("bail").Because(dump);
        await Assert.That(rec.Reason).StartsWith("wrapper error: ").Because(dump);
        await Assert.That(rec.Kept).IsEqualTo(0).Because(dump);
    }

    [Test]
    public async Task A_clean_run_still_writes_a_record_and_it_accounts_for_every_candidate()
    {
        var r = Snippets.Rewrite(Clean);
        var rec = Recovery(r);

        // The invariant the whole ticket rests on: the record is written on EVERY run, so
        // its absence means the wrapper never ran rather than "nothing was lost".
        await Assert.That(rec.Outcome).IsEqualTo("ok").Because(r.Dump());
        await Assert.That(rec.Collected).IsEqualTo(rec.Kept).Because(r.Dump());
        await Assert.That(rec.Kept).IsEqualTo(r.Catalog.Count).Because(r.Dump());
        await Assert.That(rec.Files.SelectMany(f => f.Losses)).IsEmpty().Because(r.Dump());
    }

    [Test]
    public async Task A_parse_gate_narrowing_records_what_it_dropped_and_the_diagnostic()
    {
        var r = Snippets.Rewrite(ParseGateNarrows);
        var rec = Recovery(r);
        var f = rec.For("Snippet.fs");

        await Assert.That(rec.Outcome).IsEqualTo("ok").Because(r.Dump());
        await Assert.That(f.Kept).IsEqualTo(r.Catalog.Count).Because(r.Dump());
        await Assert.That(f.Collected - f.Kept).IsEqualTo(2).Because(r.Dump());

        var loss = f.Losses.Single();
        await Assert.That(loss.Reason).IsEqualTo("parse-gate").Because(r.Dump());
        await Assert.That(loss.Dropped).IsEqualTo(2).Because(r.Dump());
        await Assert.That(loss.Reverted).IsFalse().Because(r.Dump());
        // The diagnostic is what tells a 2-arm narrowing from a 615-candidate revert apart
        // without rerunning the build — #229 stayed invisible for two tickets precisely
        // because the gate reported a count and no diagnostic.
        await Assert.That(loss.Diagnostic).IsNotEmpty().Because(r.Dump());
    }

    [Test]
    public async Task A_whole_file_revert_is_marked_as_one_and_zeroes_the_file()
    {
        var r = Snippets.Rewrite(ParseGateRevertsWholeFile);
        var rec = Recovery(r);
        var f = rec.For("Snippet.fs");

        await Assert.That(r.Catalog).IsEmpty().Because(r.Dump());
        await Assert.That(f.Kept).IsEqualTo(0).Because(r.Dump());
        await Assert.That(f.Collected).IsGreaterThan(0).Because(r.Dump());

        var loss = f.Losses.Single();
        await Assert.That(loss.Reverted).IsTrue().Because(r.Dump());
        await Assert.That(loss.Reason).IsEqualTo("parse-gate").Because(r.Dump());
        await Assert.That(loss.Dropped).IsEqualTo(f.Collected).Because(r.Dump());
    }

    [Test]
    public async Task Backstop_arm_drops_are_recorded_against_their_file_and_merged()
    {
        var r = Snippets.Rewrite(BackstopDropsArms);
        var rec = Recovery(r);
        var f = rec.For("Snippet.fs");

        await Assert.That(rec.Outcome).IsEqualTo("ok").Because(r.Dump());
        await Assert.That(f.Kept).IsEqualTo(r.Catalog.Count).Because(r.Dump());
        await Assert.That(f.Collected).IsGreaterThan(f.Kept).Because(
            $"the string `+` site was expected to lose arms to the backstop:\n{r.Dump()}");

        // ONE row, not one per dropped arm. A 600-drop file on Fantomas.Core would
        // otherwise carry 600 rows saying the same thing, and the record has to be
        // readable to be worth writing.
        var loss = f.Losses.Single(l => l.Reason == "backstop");
        await Assert.That(loss.Dropped).IsEqualTo(f.Collected - f.Kept).Because(r.Dump());
        await Assert.That(loss.Reverted).IsFalse().Because(r.Dump());
        await Assert.That(loss.Diagnostic).IsNotEmpty().Because(r.Dump());
    }

    private static FsRecovery Recovery(Rewritten r) =>
        r.Recovery ?? throw new InvalidOperationException($"no recovery sidecar was written:\n{r.Dump()}");
}
