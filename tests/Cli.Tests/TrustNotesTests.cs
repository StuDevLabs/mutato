using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The trust banner's sentences, built from the run's #170 findings. The invariant that
/// matters most is the empty list: a clean run renders NO banner, so any note appearing
/// unprompted would stamp every clean report with a false warning.
/// </summary>
public class TrustNotesTests
{
    [Test]
    public async Task Clean_run_produces_no_notes()
    {
        // Recheck ran, reproduced the baseline (idempotent), found nothing first-touch;
        // no audit requested.
        var scan = Scan(new RecheckResult(MutantsCovered: 5, Passed: 10, Failed: 0));
        await Assert.That(TrustNotes.For(audit: null, scan)).IsEmpty();
    }

    [Test]
    public async Task Non_idempotent_suite_is_called_out()
    {
        // The second unmutated pass failed tests: state accumulates between runs.
        var scan = Scan(new RecheckResult(MutantsCovered: 5, Passed: 8, Failed: 2));
        var notes = TrustNotes.For(audit: null, scan);
        await Assert.That(notes).Count().IsEqualTo(1);
        await Assert.That(notes[0]).Contains("not idempotent");
    }

    [Test]
    public async Task First_touch_mutants_left_warm_are_called_out()
    {
        // Pass 1 covered mutants 1 and 2; the pass-2 file records only 2 executing again,
        // so mutant 1 is first-touch-only. Nothing rerouted it (Apply never ran), so its
        // warm verdict depends on lane order — the note must say so.
        var pass2File = Path.GetTempFileName();
        File.WriteAllLines(pass2File, ["2\tTestA"]);
        try
        {
            var scan = new FirstTouchScan(
                new BaselineOutcomeView(Passed: 10, new RecheckResult(MutantsCovered: 2, Passed: 10, Failed: 0), pass2File),
                pass1: new() { [1] = ["TestA"], [2] = ["TestA"] },
                warm: [Mut(1), Mut(2)], cold: [], workers: 1, coldRunMs: 0);
            var notes = TrustNotes.For(audit: null, scan);
            await Assert.That(scan.Found).IsEqualTo(1);
            await Assert.That(notes).Count().IsEqualTo(1);
            await Assert.That(notes[0]).Contains("first touch");
        }
        finally { File.Delete(pass2File); }
    }

    [Test]
    public async Task Audit_divergences_are_called_out_and_a_clean_audit_is_not()
    {
        var scan = Scan(recheck: null);   // no --recheck this run
        var divergence = new IsolationAudit.Divergence(Mut(7), MutantStatus.Killed, MutantStatus.Survived, null);

        var dirty = TrustNotes.For(new IsolationAudit(Sampled: 20, [divergence], Flaky: []), scan);
        await Assert.That(dirty).Count().IsEqualTo(1);
        await Assert.That(dirty[0]).Contains("isolation audit");

        // Flaky-only flips are a timing note, not contamination — no trust banner.
        var flakyOnly = TrustNotes.For(new IsolationAudit(Sampled: 20, [], Flaky: [divergence]), scan);
        await Assert.That(flakyOnly).IsEmpty();
    }

    private static FirstTouchScan Scan(RecheckResult? recheck) => new(
        new BaselineOutcomeView(Passed: 10, recheck, RecheckFile: null),
        pass1: new(), warm: [], cold: [], workers: 1, coldRunMs: 0);

    private static Mutant Mut(int id) => new()
    {
        Id = id, DeclaringType = "T", MethodName = "M", Operator = "Arithmetic", Symbol = "+ -> -",
    };
}
