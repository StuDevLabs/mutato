using System.Text.Json;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The consumer half of the recovery record: the sidecar fsc-mutato writes beside the catalog, read back
/// and turned into the two things a user sees — the build-phase breakdown and the trust
/// note that qualifies the score.
///
/// <para>The bar that matters most is the negative one. This record is absent for the whole
/// C# front-end, which writes no sidecar, and absent-or-clean is the overwhelmingly common
/// case; a reader that spoke up unprompted would stamp every clean run with a warning about
/// mutants it never lost.</para>
/// </summary>
public class InstrumentationRecoveryTests
{
    [Test]
    public async Task No_sidecar_is_no_report()
    {
        var catalog = Path.Combine(Path.GetTempPath(), $"mutato-rec-{Guid.NewGuid():N}.json");
        await Assert.That(InstrumentationRecovery.Load(catalog)).IsNull();
        await Assert.That(TrustNotes.For(audit: null, Scan(), recovery: null)).IsEmpty();
    }

    [Test]
    public async Task A_clean_record_reports_nothing()
    {
        var rec = Record("ok", "", [File("A.fs", 40, 40)]);
        await Assert.That(rec.Lost).IsEqualTo(0);
        await Assert.That(rec.BuildLines()).IsEmpty();
        await Assert.That(TrustNotes.For(audit: null, Scan(), rec)).IsEmpty();
    }

    [Test]
    public async Task A_lossy_record_names_the_files_and_qualifies_the_score()
    {
        // A real record's shape at 1/1000 scale: one whole-file revert dwarfing an
        // ordinary arm-at-a-time drop next door.
        var rec = Record("ok", "",
        [
            File("CodePrinter.fs", 615, 0,
                new RecoveryLoss("parse-gate", 1, false, "/o/m/CodePrinter.fs(9,3): error FS0010: unexpected token"),
                new RecoveryLoss(
                    "backstop",
                    614,
                    true,
                    "/obj/mutato/debug/mutants/CodePrinter.fs(12,4): error FS0001: type mismatch")),
            File("Context.fs", 40, 37, new RecoveryLoss("backstop", 3, false, "Context.fs(9,5): error FS0001: …")),
        ]);

        await Assert.That(rec.Lost).IsEqualTo(618);
        await Assert.That(rec.RevertedFiles).IsEqualTo(1);

        var lines = rec.BuildLines().ToList();
        await Assert.That(lines[0]).Contains("kept 37 of 655");
        // Ordered by loss: the revert is the actionable one, and it must not sort below a
        // three-arm drop just because the file came later in argv.
        await Assert.That(lines[1]).Contains("CodePrinter.fs");
        // The revert's own count, not just the word "reverted" — 614 against the 1 beside
        // it is the whole reason a revert is worth naming separately.
        await Assert.That(lines[1]).Contains("614 lost when the backstop reverted the whole file");
        await Assert.That(lines[1]).Contains("1 by parse-gate");
        // The revert's diagnostic wins over the arm drop's, and the obj/mutato mirror path
        // fsc blames is stripped — it is a hundred characters ahead of the sentence.
        await Assert.That(lines[2]).IsEqualTo("          CodePrinter.fs(12,4): error FS0001: type mismatch");
        await Assert.That(lines.Any(l => l.Contains("Context.fs") && l.Contains("3 by backstop"))).IsTrue();

        var notes = TrustNotes.For(audit: null, Scan(), rec);
        await Assert.That(notes).Count().IsEqualTo(1);
        await Assert.That(notes[0].Title).IsEqualTo("618 of 655 possible mutants dropped");
        await Assert.That(notes[0].Facts[1].Value).StartsWith("CodePrinter.fs (615)");
    }

    [Test]
    public async Task A_bail_round_trips_and_is_not_an_empty_project()
    {
        var rec = RoundTrip(Record("bail", "error outside mutated files: phantom.fs(1,17): error FS0001",
            [File("Snippet.fs", 6, 0)]));

        await Assert.That(rec.Bailed).IsTrue();
        await Assert.That(rec.Reason).Contains("outside mutated files");
        // An empty project collects zero; a bail collects and then abandons. Same missing
        // catalog on disk, different record — which is the whole point of writing one.
        await Assert.That(rec.Collected).IsEqualTo(6);
        await Assert.That(rec.Kept).IsEqualTo(0);
    }

    [Test]
    public async Task A_corrupt_sidecar_is_ignored_rather_than_fatal()
    {
        // It qualifies a score; it never gates a run.
        await Assert.That(Written("{ not json")).IsNull();
    }

    [Test]
    public async Task A_short_sidecar_reads_back_without_throwing()
    {
        // The producer is fsc-mutato, a different process in a different language: every
        // field is a claim. A record missing its arrays must degrade, not NRE halfway
        // through the build phase of someone's run.
        var rec = Written("""{"Outcome":"ok","Collected":3,"Kept":3}""")!;
        await Assert.That(rec.Files).IsEmpty();
        await Assert.That(rec.Reason).IsEqualTo("");
        await Assert.That(rec.RevertedFiles).IsEqualTo(0);
        await Assert.That(rec.BuildLines()).IsEmpty();
    }

    [Test]
    public async Task Only_the_persisted_cache_keeps_its_sidecar()
    {
        // The disabled (--shared-output) cache's catalog is a per-run temp with no reusing
        // run to serve, and F# writes a record on EVERY run — clean ones included — so a
        // reader that left the file behind would leak one per invocation.
        var catalog = Path.Combine(Path.GetTempPath(), $"mutato-rec-{Guid.NewGuid():N}.json");
        var sidecar = InstrumentationRecovery.PathFor(catalog);
        var json = JsonSerializer.Serialize(Record("ok", "", [File("A.fs", 40, 40)]));

        System.IO.File.WriteAllText(sidecar, json);
        await Assert.That(BuildTooling.ReportRecovery(catalog, persisted: true)).IsNotNull();
        await Assert.That(System.IO.File.Exists(sidecar)).IsTrue();

        // Read first, then delete: the record still reaches the caller.
        await Assert.That(BuildTooling.ReportRecovery(catalog, persisted: false)).IsNotNull();
        await Assert.That(System.IO.File.Exists(sidecar)).IsFalse();
    }

    [Test]
    public async Task Each_bail_verdict_is_explained_as_itself()
    {
        // The bails are not one failure. Only the unattributable one is the engine failing
        // open on an error it could blame on nobody; a non-convergence bail attributed every
        // error it saw and simply ran out of passes.
        await Assert.That(BuildTooling.ExplainBail("error outside mutated files: phantom.fs(1,17): error FS0001"))
            .Contains("could not attribute");
        await Assert.That(BuildTooling.ExplainBail("backstop did not converge in 10 passes"))
            .DoesNotContain("could not attribute");
        await Assert.That(BuildTooling.ExplainBail("backstop did not converge in 10 passes"))
            .Contains("ran out of passes");
        await Assert.That(BuildTooling.ExplainBail("backstop made no progress"))
            .DoesNotContain("could not attribute");
        await Assert.That(
                BuildTooling.ExplainBail(
                    "unlocated compile failure: fsc exited 1 with no file(line,col) error: error FS0193: internal error"))
            .Contains("without naming a file and line");
        // csc-mutato's own verdicts: its backstop never forwards an error it saw, so a
        // failed real compile is csc disagreeing with the in-process one, not an attribution.
        await Assert.That(
                BuildTooling.ExplainBail(
                "mutated compile failed: C.cs(3,1): error CS1028: Unexpected preprocessor directive"))
            .Contains("real compiler rejected");
        await Assert.That(BuildTooling.ExplainBail("wrapper error: InvalidOperationException: boom"))
            .Contains("wrapper itself failed");
        // The injected runtime failing is mutato's bug, and a language-version error
        // there names the setting that works around it.
        await Assert.That(
                BuildTooling.ExplainBail(
                "injected runtime failed to compile: /src/obj/mutants/__MutantContext.g.cs(10,1): error CS8773: Feature 'file-scoped namespace' is not available in C# 9.0. Please use language version 10.0 or greater."))
            .Contains("LangVersion");
        await Assert.That(
                BuildTooling.ExplainBail(
                "injected runtime failed to compile: /src/obj/mutants/__MutantContext.g.cs(40,9): error CS0246: The type or namespace name 'AsyncLocal<>' could not be found"))
            .Contains("mutato bug").And.DoesNotContain("LangVersion");
        // A framework without AppDomain (netstandard1.x is refused before the build) is the target's
        // framework, not a mutato bug.
        await Assert.That(
                BuildTooling.ExplainBail(
                "injected runtime failed to compile: /src/obj/mutants/__MutantContext.g.cs(67,26): error CS0103: The name 'AppDomain' does not exist in the current context"))
            .Contains("netstandard2.0").And.DoesNotContain("mutato bug");
        // The reason is free text from another process: an unrecognised verdict gets no
        // gloss rather than a guess, and the verbatim line above still stands.
        await Assert.That(BuildTooling.ExplainBail("something a later fsc-mutato invented")).IsNull();
    }

    [Test]
    public async Task Excluded_code_is_said_by_reason_and_kind()
    {
        var rec = RoundTrip(Record("ok", "", [File("A.cs", 40, 40)]) with
        {
            Excluded =
            [
                new(Exclusions.ExcludeFromCodeCoverage, Exclusions.Type, 20),
                new(Exclusions.ExcludeFromCodeCoverage, Exclusions.Member, 1),
                new(Exclusions.IgnoreMethods, Exclusions.Call, 5),
                new(Exclusions.Invariant, Exclusions.Call, 3),
                new(Exclusions.ExcludeFiles, Exclusions.File, 47),
            ],
        });

        await Assert.That(rec.ExcludedSaid(invariants: false)).IsEqualTo(
            "20 types and 1 member excluded by [ExcludeFromCodeCoverage]; 5 calls excluded by ignore-methods; "
            + "47 files excluded by exclude-files");
        await Assert.That(rec.ExcludedSaid(invariants: true)).EndsWith(
            "; 3 calls left unmutated as invariants (asserts, argument guards, disposal)");
        // The build summary says what the author excluded, and leaves out the invariants every target has.
        await Assert.That(rec.BuildLines()).IsEquivalentTo([
            "  not mutated: 20 types and 1 member excluded by [ExcludeFromCodeCoverage]; 5 calls excluded by ignore-methods; "
            + "47 files excluded by exclude-files",
        ]);
    }

    [Test]
    public async Task Excluded_operators_disabled_mutants_and_comment_warnings_are_said()
    {
        var rec = RoundTrip(Record("ok", "", [File("A.cs", 40, 40)]) with
        {
            Excluded =
            [
                new(Exclusions.DisableComment, Exclusions.Mutant, 4),
                new(Exclusions.ExcludeOperators, Exclusions.Mutant, 12),
            ],
            Warnings = [
                .. Enumerable.Range(1, 12).Select(i => $"A.cs:{i}: `// mutation disable linq` leaves no mutant out")
            ],
        });

        await Assert.That(rec.ExcludedSaid(invariants: false)).IsEqualTo(
            "12 mutants excluded by exclude-operators; 4 mutants disabled by comments");
        var lines = rec.BuildLines().ToList();
        await Assert.That(lines[1]).IsEqualTo(
            "  ! disable comment A.cs:1: `// mutation disable linq` leaves no mutant out");
        await Assert.That(lines.Count(l => l.StartsWith("  ! disable comment", StringComparison.Ordinal))).IsEqualTo(
            10);
        await Assert.That(lines[^1]).IsEqualTo("      … and 2 more disable comment warning(s)");
    }

    [Test]
    public async Task Literals_too_large_to_instrument_are_said_in_the_build_summary()
    {
        var rec = RoundTrip(Record("ok", "", [File("Table.fs", 2, 2)]) with
        {
            Excluded = [new(Exclusions.LargeLiteral, Exclusions.Literal, 2)],
        });

        await Assert.That(rec.BuildLines()).IsEquivalentTo([
            "  not mutated: 2 literals left unmutated as too large to instrument in one method",
        ]);
    }

    [Test]
    public async Task Members_that_call_InlineIL_are_said_in_the_build_summary()
    {
        var rec = RoundTrip(Record("ok", "", [File("Helpers.cs", 2, 2)]) with
        {
            Excluded = [new(Exclusions.InlineIl, Exclusions.Member, 3)],
        });

        await Assert.That(rec.BuildLines()).IsEquivalentTo([
            "  not mutated: 3 members left unmutated as InlineIL.Fody rewrites their IL",
        ]);
    }

    [Test]
    public async Task A_record_without_warnings_reads_as_none()
    {
        var rec = Written("""{"Outcome":"ok","Collected":3,"Kept":3,"Files":[]}""")!;

        await Assert.That(rec.Warnings).IsEmpty();
        await Assert.That(rec.BuildLines()).IsEmpty();
    }

    [Test]
    public async Task Invariants_alone_are_no_build_line()
    {
        var rec = Record("ok", "", [File("A.cs", 40, 40)]) with
        {
            Excluded = [new(Exclusions.Invariant, Exclusions.Call, 3)],
        };

        await Assert.That(rec.BuildLines()).IsEmpty();
        await Assert.That(rec.ExcludedSaid(invariants: false)).IsNull();
    }

    [Test]
    public async Task A_record_without_exclusions_says_none()
    {
        var rec = Written("""{"Outcome":"ok","Collected":3,"Kept":3,"Files":[]}""")!;

        await Assert.That(rec.Excluded).IsEmpty();
        await Assert.That(rec.ExcludedSaid(invariants: true)).IsNull();
    }

    [Test]
    public async Task Several_targets_exclusions_add_up()
    {
        var a = Record("ok", "", []) with
        {
            Excluded =
            [
                new(Exclusions.ExcludeFromCodeCoverage, Exclusions.Type, 2),
                new(Exclusions.Invariant, Exclusions.Call, 1),
            ],
        };
        var b = Record("ok", "", []) with { Excluded = [new(Exclusions.ExcludeFromCodeCoverage, Exclusions.Type, 3)] };

        await Assert.That(InstrumentationRecovery.Combine([a, null, b])!.ExcludedSaid(invariants: true)).IsEqualTo(
            "5 types excluded by [ExcludeFromCodeCoverage]; 1 call left unmutated as invariants (asserts, argument guards, disposal)");
    }

    private static InstrumentationRecovery? Written(string json)
    {
        var catalog = Path.Combine(Path.GetTempPath(), $"mutato-rec-{Guid.NewGuid():N}.json");
        System.IO.File.WriteAllText(InstrumentationRecovery.PathFor(catalog), json);
        try
        {
            return InstrumentationRecovery.Load(catalog);
        }
        finally
        {
            System.IO.File.Delete(InstrumentationRecovery.PathFor(catalog));
        }
    }

    /// <summary>Through the wire, because the producer is F# and the consumer is C#: these
    /// two records only ever meet as JSON on disk.</summary>
    private static InstrumentationRecovery RoundTrip(InstrumentationRecovery rec)
    {
        var catalog = Path.Combine(Path.GetTempPath(), $"mutato-rec-{Guid.NewGuid():N}.json");
        System.IO.File.WriteAllText(InstrumentationRecovery.PathFor(catalog), JsonSerializer.Serialize(rec));
        try
        {
            return InstrumentationRecovery.Load(catalog)!;
        }
        finally
        {
            System.IO.File.Delete(InstrumentationRecovery.PathFor(catalog));
        }
    }

    private static InstrumentationRecovery Record(string outcome, string reason, RecoveryFile[] files) =>
        new(outcome, reason, files.Sum(f => f.Collected), files.Sum(f => f.Kept), files);

    private static RecoveryFile File(string name, int collected, int kept, params RecoveryLoss[] losses) =>
        new(Path.Combine("/repo/src", name), collected, kept, losses);

    private static FirstTouchScan Scan() => new(
        new BaselineOutcomeView(Passed: 10, Recheck: null, RecheckFile: null),
        pass1: new(), warm: [], cold: [], workers: 1, coldRunMs: 0);
}
