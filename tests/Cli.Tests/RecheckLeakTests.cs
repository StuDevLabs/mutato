using Mutato.Cli;
using static Cli.Tests.ExitCodeTests;

namespace Cli.Tests;

/// <summary>
/// Two tests, each re-adding a key to a static dictionary, failed the second unmutated pass, and
/// the run said "NO verdict in this run is reproducible" although ground truth agreed with it everywhere but the
/// static cache. A leak whose failures stay in <see cref="RecheckLeak.ContainedAtMost"/> classes names them, says
/// which mutants it puts most at risk, and offers the flag that leaves them out; one that spreads keeps the strong wording.
/// </summary>
public class RecheckLeakTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-recheck-leak-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    private const string Time = "SmartFormat.Tests.Extensions.TimeFormatterTests";
    private const string Languages = "SmartFormat.Tests.Utilities.CommonLanguagesTimeTextInfoTests";

    // The coverage pass: mutants 1-3 covered by the leaking tests (by uid), 4-6 by others, 7 by nothing.
    private string CovFile()
    {
        var cov = Path.Combine(dir, "cov");
        File.WriteAllLines(cov,
        [
            $"1\t{Time}.Fallback(False)\tOther.A",
            $"2\t{Languages}.Add_Valid",
            $"3\t{Time}.Fallback(False)",
            "4\tOther.A",
            "5\tOther.B",
            "6\tOther.A\tOther.B",
            "7",
        ]);
        return cov;
    }

    private string RecheckFile(params string[] failedRows)
    {
        var f = Path.Combine(dir, "recheck");
        File.WriteAllLines(f, ["1\t"]);
        File.WriteAllLines(f + ".failed", failedRows);
        return f;
    }

    private static RecheckResult Failed(int n) => new(MutantsCovered: 6, Passed: 10 - n, Failed: n);

    [Test]
    public async Task Failures_in_two_classes_are_named_with_the_mutants_they_put_at_risk()
    {
        // The host gave one class; the other is read off the qualified uid.
        var leak = RecheckLeak.Read(10, Failed(2),
            RecheckFile($"{Time}.Fallback(False)\t{Time}", $"{Languages}.Add_Valid\t"), CovFile());

        await Assert.That(leak).IsNotNull();
        await Assert.That(leak!.Tests).IsEqualTo(2);
        await Assert.That(leak.Mutants).IsEqualTo(3);
        await Assert.That(leak.Covered).IsEqualTo(6);
        await Assert.That(leak.Exclude).IsEqualTo($"{Time},{Languages}");
        await Assert.That(leak.Named()).IsEqualTo($"{Time} (1 test) and {Languages} (1 test)");

        // Read once, then discarded: the sidecar names the failed tests, and nothing reads it again.
        var recheck = Path.Combine(dir, "recheck");
        RecheckLeak.Discard(recheck);
        await Assert.That(File.Exists(recheck + ".failed")).IsFalse();
        RecheckLeak.Discard(recheck); // already gone: no throw
        RecheckLeak.Discard(null);
    }

    // The flag is printed to paste: a class name a shell would read anything in is quoted as one argument.
    [Test]
    public async Task The_suggested_exclude_is_one_shell_argument()
    {
        await Assert.That(new RecheckLeak([("Ns.Outer+Inner", 1), (Time, 1)], 2, 1, 1).Exclude)
            .IsEqualTo($"Ns.Outer+Inner,{Time}");
        await Assert.That(new RecheckLeak([("Ns.Price$Tests", 1)], 1, 1, 1).Exclude)
            .IsEqualTo(ProjectPicker.Quote("Ns.Price$Tests"));
        await Assert.That(new RecheckLeak([("Ns.Price$Tests", 1)], 1, 1, 1).Exclude).StartsWith("'");
    }

    [Test]
    public async Task A_leak_that_spreads_or_cannot_be_told_keeps_the_strong_wording()
    {
        var cov = CovFile();
        // A third class.
        await Assert.That(RecheckLeak.Read(10, Failed(3),
            RecheckFile($"{Time}.Fallback(False)\t", $"{Languages}.Add_Valid\t", "Other.A\t"), cov)).IsNull();
        // A test whose class neither the host nor its name gives.
        await Assert.That(RecheckLeak.Read(10, Failed(2),
            RecheckFile($"{Time}.Fallback(False)\t", "Bare\t"), cov)).IsNull();
        // A failure listed twice, or one the first pass never ran.
        await Assert.That(RecheckLeak.Read(10, Failed(2),
            RecheckFile($"{Time}.Fallback(False)\t", $"{Time}.Fallback(False)\t"), cov)).IsNull();
        await Assert.That(RecheckLeak.Read(10, Failed(1), RecheckFile($"{Time}.Never_ran\t"), cov)).IsNull();
        // More failures than the worker listed.
        await Assert.That(RecheckLeak.Read(10, Failed(3),
            RecheckFile($"{Time}.Fallback(False)\t", $"{Languages}.Add_Valid\t"), cov)).IsNull();
        // More results the second time: not the suite the first pass ran.
        await Assert.That(RecheckLeak.Read(10, new RecheckResult(MutantsCovered: 6, Passed: 10, Failed: 1),
            RecheckFile($"{Time}.Fallback(False)\t"), cov)).IsNull();
        // A pass over some of the tests is held to what those passed first, not to the whole suite.
        await Assert.That(RecheckLeak.Read(10, new RecheckResult(MutantsCovered: 3, Passed: 2, Failed: 1, Expected: 3),
            RecheckFile($"{Time}.Fallback(False)\t"), cov)).IsNotNull();
        await Assert.That(RecheckLeak.Read(10, new RecheckResult(MutantsCovered: 3, Passed: 1, Failed: 1, Expected: 3),
            RecheckFile($"{Time}.Fallback(False)\t"), cov)).IsNull();
        // Fewer tests ran the second time: the missing ones may be anywhere.
        await Assert.That(RecheckLeak.Read(12, Failed(1), RecheckFile($"{Time}.Fallback(False)\t"), cov)).IsNull();
        // A clean pass, or no list of failures (a worker that writes none).
        await Assert.That(RecheckLeak.Read(10, Failed(0), RecheckFile(), cov)).IsNull();
        await Assert.That(RecheckLeak.Read(10, Failed(1), Path.Combine(dir, "none"), cov)).IsNull();
    }

    [Test]
    public async Task The_trust_note_and_summary_row_speak_for_the_classes_only()
    {
        var leak = new RecheckLeak([(Time, 2)], Tests: 2, Mutants: 41, Covered: 1653);
        var scan = new FirstTouchScan(new BaselineOutcomeView(Passed: 10, Failed(2), RecheckFile: null, Leak: leak),
            pass1: new(), warm: [], cold: [], workers: 1, coldRunMs: 0);

        var note = TrustNotes.For(audit: null, scan).Single();
        await Assert.That(note.Title).IsEqualTo("Some tests leave state behind");
        await Assert.That(note.Facts).IsEquivalentTo(new TrustFact[]
        {
            new("Tests", $"{Time} (2 tests)"),
            new("Mutants at risk", $"41 of {1653:N0} covered"),
        });
        await Assert.That(note.Fix).IsEqualTo($"`--exclude-test-class {Time}` leaves them out.");
        await Assert.That(note.Effect).DoesNotContain("Any verdict here may change");

        var row = TrustRow(Summary(Outcome(10, 2), null) with { SuiteIdempotent = false, Leak = leak });
        await Assert.That(row).IsEqualTo(
            "  trust     ⚠ 2 test(s) in 1 class(es) fail a second unmutated run — the 41 mutants they cover are the most "
            + $"at risk · --exclude-test-class {Time}");

        // A second suite failing too: the note can't speak for one suite's classes alone.
        await Assert.That(TrustNotes.For(audit: null, scan, leakSpreads: true).Single().Effect)
            .Contains("Any verdict here may change on another run");

        // Spread: the run disowns every verdict.
        var spread = new FirstTouchScan(new BaselineOutcomeView(Passed: 10, Failed(2), RecheckFile: null),
            pass1: new(), warm: [], cold: [], workers: 1, coldRunMs: 0);
        await Assert.That(TrustNotes.For(audit: null, spread).Single().Effect)
            .Contains("Any verdict here may change on another run");
        await Assert.That(TrustRow(Summary(Outcome(10, 2), null) with { SuiteIdempotent = false }))
            .Contains("NO verdict here is reproducible");
    }

    private static string? TrustRow(Mutato.Cli.Presentation.RunSummary s) =>
        SummaryRenderer.Render(s, color: false).SingleOrDefault(l => l.StartsWith("  trust ", StringComparison.Ordinal));
}
