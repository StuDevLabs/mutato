using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The trust banner's sentences, built from the run's findings. The invariant that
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
    public async Task A_missing_recheck_result_alone_does_not_raise_a_warning()
    {
        var scan = Scan(recheck: null);
        await Assert.That(TrustNotes.For(audit: null, scan, unansweredRechecks: [])).IsEmpty();
    }

    [Test]
    public async Task Unanswered_rechecks_warn_about_false_survivors_in_the_affected_suites()
    {
        var scan = Scan(recheck: null);
        var note = TrustNotes.For(audit: null, scan, unansweredRechecks: ["Unit.Tests", "Integration.Tests"]).Single();

        await Assert.That(note.Caution).IsTrue();
        await Assert.That(note.Facts.Single()).IsEqualTo(new TrustFact("Suites", "Unit.Tests, Integration.Tests"));
        await Assert.That(note.Effect).Contains("first-touch scan");
        await Assert.That(note.Effect).Contains("false survivor");
        await Assert.That(note.Text).Contains("Unit.Tests, Integration.Tests");
    }

    [Test]
    public async Task Non_idempotent_suite_is_called_out()
    {
        // The second unmutated pass failed tests: state accumulates between runs.
        var scan = Scan(new RecheckResult(MutantsCovered: 5, Passed: 8, Failed: 2));
        var notes = TrustNotes.For(audit: null, scan);
        await Assert.That(notes).Count().IsEqualTo(1);
        await Assert.That(notes[0].Effect).Contains("second time in the same process");
        await Assert.That(notes[0].Caution).IsTrue();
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
                new BaselineOutcomeView(
                    Passed: 10,
                    new RecheckResult(MutantsCovered: 2, Passed: 10, Failed: 0),
                    pass2File),
                pass1: new() { [1] = ["TestA"], [2] = ["TestA"] },
                warm: [Mut(1), Mut(2)], cold: [], workers: 1, coldRunMs: 0);
            var notes = TrustNotes.For(audit: null, scan);
            await Assert.That(scan.Found).IsEqualTo(1);
            await Assert.That(notes).Count().IsEqualTo(1);
            await Assert.That(notes[0].Title).Contains("first-touch");
            await Assert.That(notes[0].Caution).IsTrue();
        }
        finally
        {
            File.Delete(pass2File);
        }
    }

    [Test]
    public async Task First_touch_mutants_past_the_reroute_budget_are_named_by_id()
    {
        // The count alone would leave the reader unable to tell WHICH verdicts to distrust. Four
        // first-touch mutants against a 30 s cold run and a 60 s budget: two go cold (the lowest
        // ids, so two runs of one catalog agree), and the other two are the ones left warm.
        var pass2File = Path.GetTempFileName();
        File.WriteAllLines(pass2File, ["9\tTestA"]);
        try
        {
            var warm = new List<Mutant> { Mut(4), Mut(1), Mut(3), Mut(2), Mut(9) };
            var cold = new List<Mutant>();
            var scan = new FirstTouchScan(
                new BaselineOutcomeView(
                    Passed: 10,
                    new RecheckResult(MutantsCovered: 5, Passed: 10, Failed: 0),
                    pass2File),
                pass1: new() { [1] = ["TestA"], [2] = ["TestA"], [3] = ["TestA"], [4] = ["TestA"], [9] = ["TestA"] },
                warm: warm, cold: cold, workers: 1, coldRunMs: 30_000);
            // Before Apply nothing has moved, so all of them are still warm, as the banner says.
            await Assert.That(scan.LeftWarm).IsEquivalentTo(new[] { 1, 2, 3, 4 });

            scan.Apply(new PlainRunUi(TimeProvider.System));

            await Assert.That(cold.Select(m => m.Id)).IsEquivalentTo(new[] { 1, 2 });
            await Assert.That(scan.LeftWarm).IsEquivalentTo(new[] { 3, 4 });
            await Assert.That(scan.LeftWarm.Count).IsEqualTo(scan.Found - scan.Rerouted);

            // The banner counts what the reports mark: a cold run that went on to decide one of them takes it out,
            // and with none left the sentence goes too.
            await Assert.That(TrustNotes.For(null, scan).Single().Title).StartsWith("2 first-touch mutants not run");
            await Assert.That(TrustNotes.For(null, scan, leftWarm: new HashSet<int> { 4 }).Single().Title)
                .StartsWith("1 first-touch mutant not run");
            await Assert.That(TrustNotes.For(null, scan, leftWarm: new HashSet<int>())).IsEmpty();
        }
        finally
        {
            File.Delete(pass2File);
        }
    }

    [Test]
    public async Task Audit_divergences_are_called_out_and_a_clean_audit_is_not()
    {
        var scan = Scan(recheck: null); // no --recheck this run
        var divergence = new IsolationAudit.Divergence(Mut(7), MutantStatus.Killed, MutantStatus.Survived, null);

        var dirty = TrustNotes.For(new IsolationAudit(Sampled: 20, [divergence], Flaky: []), scan);
        await Assert.That(dirty).Count().IsEqualTo(1);
        await Assert.That(dirty[0].Title).IsEqualTo("1 of 20 mutants changed verdict in the isolation audit");
        await Assert.That(dirty[0].Caution).IsTrue();

        // Flaky-only flips are a timing note, not contamination — no trust banner.
        var flakyOnly = TrustNotes.For(new IsolationAudit(Sampled: 20, [], Flaky: [divergence]), scan);
        await Assert.That(flakyOnly).IsEmpty();
    }

    [Test]
    public async Task Worker_recycles_are_called_out_and_a_quiet_drift_watch_is_not()
    {
        var scan = Scan(new RecheckResult(MutantsCovered: 5, Passed: 10, Failed: 0));

        // The normal run: the watch saw nothing, so it says nothing. A guard that stamps every
        // clean report with a warning is a guard nobody reads.
        await Assert.That(TrustNotes.For(null, scan, null, new WarmRecycles(0, 0, 0))).IsEmpty();

        var drifted = TrustNotes.For(null, scan, null, new WarmRecycles(Drift: 2, Burst: 0, Requeued: 0));
        await Assert.That(drifted).Count().IsEqualTo(1);
        await Assert.That(drifted[0].Title).IsEqualTo("2 test workers restarted for slowing down");
        // The point of the note: verdicts STAND. Absorbing drift into a budget is what this
        // design refuses to do, and the banner must not imply the numbers were massaged.
        await Assert.That(drifted[0].Effect).Contains("verdicts stand");
        // How the run went, not a verdict in doubt: the report folds it away rather than raise the alarm.
        await Assert.That(drifted[0].Caution).IsFalse();

        // The three causes read differently and get their own sentences — and requeue-once is
        // its OWN sentence, not a clause of the burst one, because it fires on every
        // coop-timeout with no burst precondition. A squeezed run requeues and never recycles.
        var burst = TrustNotes.For(null, scan, null, new WarmRecycles(Drift: 0, Burst: 1, Requeued: 3));
        await Assert.That(burst).Count().IsEqualTo(2);
        await Assert.That(burst[0].Title).IsEqualTo("1 test worker restarted after repeated timeouts");
        await Assert.That(burst[0].Facts.Single().Value).IsEqualTo(
            $"{DriftDetector.BurstK} timeouts in a row, on different mutants");
        await Assert.That(burst[1].Title).IsEqualTo("3 timeouts run once more");

        var squeezed = TrustNotes.For(null, scan, null, new WarmRecycles(Drift: 0, Burst: 0, Requeued: 8));
        await Assert.That(squeezed).Count().IsEqualTo(1);
        await Assert.That(squeezed[0].Title).IsEqualTo("8 timeouts run once more");
        await Assert.That(squeezed[0].Effect).Contains("with the same time limit");
    }

    [Test]
    public async Task Recurring_failed_binds_are_called_out_and_a_clean_resolver_is_not()
    {
        var scan = Scan(new RecheckResult(MutantsCovered: 5, Passed: 10, Failed: 0));

        // The healthy case is every run anyone has ever had: the notice only exists above the
        // threshold, so nothing below it reaches here and nothing is said.
        await Assert.That(TrustNotes.For(null, scan, null, default, new BindRecurrence(0, null, 0))).IsEmpty();

        // The band this note exists for: binds piling up with the drift watch silent. The
        // 500 ms tolerance never cleared and no worker was recycled, so the sentence has to name
        // that combination rather than leave it inferred.
        var quiet = TrustNotes.For(null, scan, null, default,
            new BindRecurrence(Workers: 2, WorstName: "FSharp.Core, Version=11.0.0.0", WorstCount: 10_000));
        await Assert.That(quiet).Count().IsEqualTo(1);
        await Assert.That(quiet[0].Facts).IsEquivalentTo(new TrustFact[]
        {
            new("Assembly", "FSharp.Core, Version=11.0.0.0"),
            new("Failed loads", "at least 10,000 in one worker"),
            new("Workers restarted", "none"),
        });
        await Assert.That(quiet[0].Effect).Contains("No worker slowed down enough to be restarted");

        // The loud case reads differently and must: accumulating quietly under the tolerance and
        // accumulating far enough to retire a worker are different stories about the same run.
        var loud = TrustNotes.For(null, scan, null, new WarmRecycles(Drift: 3, Burst: 0, Requeued: 0),
            new BindRecurrence(Workers: 1, WorstName: "FSharp.Core, Version=11.0.0.0", WorstCount: 1_000));
        await Assert.That(loud).Count().IsEqualTo(2);
        await Assert.That(loud[1].Facts[2]).IsEqualTo(new TrustFact("Workers restarted", "3"));
        await Assert.That(loud[1].Effect).Contains("Workers were restarted in this run.");
    }

    private static FirstTouchScan Scan(RecheckResult? recheck) => new(
        new BaselineOutcomeView(Passed: 10, recheck, RecheckFile: null),
        pass1: new(), warm: [], cold: [], workers: 1, coldRunMs: 0);

    private static Mutant Mut(int id) => new()
    {
        Id = id,
        DeclaringType = "T",
        MethodName = "M",
        Operator = "Arithmetic",
        Symbol = "+ -> -",
    };
}
