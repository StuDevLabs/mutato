using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// #858: which warm hard kills are no verdict until read again alone, in what order the re-score reads them, and what
/// the run says about them. Memorizer's eight lanes, each calling its own containers, hard-killed 26 of 43 runs past a
/// 1 s floor at 8x or more their tests' baseline; one lane hard-killed none.
/// </summary>
public class AloneRescoreTests
{
    [Test]
    public async Task A_hard_kill_beside_other_lanes_or_before_any_test_is_held()
    {
        // The watchdog ended the run on a test beside other lanes: a busy machine can do that, at any margin.
        await Assert.That(
            AloneRescore.HoldsHardKill(WarmHostLoop.OverstayExitCode, true, true, contended: true)).IsTrue();
        // Silent past the window, or past the ceiling, beside other lanes.
        await Assert.That(AloneRescore.HoldsHardKill(null, true, true, contended: true)).IsTrue();
        // Killed from outside, as a memory cap on a busy machine does.
        await Assert.That(AloneRescore.HoldsHardKill(137, true, true, contended: true)).IsTrue();
        // No test of its own started: nothing ran that could decide it, one lane or many.
        await Assert.That(AloneRescore.HoldsHardKill(null, true, started: false, contended: false)).IsTrue();
        await Assert.That(AloneRescore.HoldsHardKill(WarmHostLoop.OverstayExitCode, true, false, false)).IsTrue();
    }

    [Test]
    public async Task A_hard_kill_alone_or_a_crash_of_its_own_is_a_verdict()
    {
        // One lane, a test running: what --workers 1 scored before stands.
        await Assert.That(AloneRescore.HoldsHardKill(WarmHostLoop.OverstayExitCode, true, true, contended: false))
            .IsFalse();
        await Assert.That(AloneRescore.HoldsHardKill(null, true, true, contended: false)).IsFalse();
        // A stack overflow aborts the worker (134), or the host exits 1: the mutant's doing wherever it runs.
        await Assert.That(AloneRescore.HoldsHardKill(134, true, true, contended: true)).IsFalse();
        await Assert.That(AloneRescore.HoldsHardKill(1, true, false, contended: true)).IsFalse();
        // A worker without progress lines can't say whether a test started.
        await Assert.That(AloneRescore.HoldsHardKill(null, false, false, contended: false)).IsFalse();
    }

    [Test]
    public async Task Alone_a_run_that_starts_no_test_is_no_verdict_unless_the_worker_crashed()
    {
        // Hard-killed alone before any test of its own started: nothing ran that could decide it.
        await Assert.That(AloneRescore.NoTestAlone(null, prg: true, started: false)).IsTrue();
        await Assert.That(AloneRescore.NoTestAlone(WarmHostLoop.OverstayExitCode, true, false)).IsTrue();
        await Assert.That(AloneRescore.NoTestAlone(137, true, false)).IsTrue();
        // A stack overflow aborts the worker before its first test (134): the mutant's doing, as in the sweep.
        await Assert.That(AloneRescore.NoTestAlone(134, true, started: false)).IsFalse();
        // A test started: the hard kill is a verdict.
        await Assert.That(AloneRescore.NoTestAlone(null, true, started: true)).IsFalse();
    }

    [Test]
    public async Task An_answered_run_alone_with_no_test_run_is_no_verdict()
    {
        // Answered, nothing run, nothing failed: the under-run the sweep scores Killed.
        await Assert.That(AloneRescore.AnsweredNoTest(new RunResult(1, 0, 0, Cancelled: false), true, false)).IsTrue();
        // Timed out cooperatively before a test of its own started.
        await Assert.That(AloneRescore.AnsweredNoTest(new RunResult(1, 0, 0, Cancelled: true), true, started: false))
            .IsTrue();
        // Timed out in a test: a hang alone.
        await Assert.That(AloneRescore.AnsweredNoTest(new RunResult(1, 0, 0, Cancelled: true), true, started: true))
            .IsFalse();
        // A worker without progress lines can't say whether a test started.
        await Assert.That(AloneRescore.AnsweredNoTest(new RunResult(1, 0, 0, Cancelled: true), false, false)).IsFalse();
        // A failing test, or some of its tests run: a verdict.
        await Assert.That(AloneRescore.AnsweredNoTest(new RunResult(1, 0, 1, Cancelled: false), true, false)).IsFalse();
        await Assert.That(AloneRescore.AnsweredNoTest(new RunResult(1, 1, 0, Cancelled: false), true, true)).IsFalse();
    }

    [Test]
    public async Task Only_a_hang_alone_counts_toward_the_streak_stop()
    {
        // Silent past its window, ended by the watchdog, or killed from outside: hung again.
        await Assert.That(AloneRescore.IsHang(null)).IsTrue();
        await Assert.That(AloneRescore.IsHang(WarmHostLoop.OverstayExitCode)).IsTrue();
        await Assert.That(AloneRescore.IsHang(137)).IsTrue();
        // The worker crashed on its own: the mutant's verdict, but no sign the suite's hangs are real.
        await Assert.That(AloneRescore.IsHang(134)).IsFalse();
        await Assert.That(AloneRescore.IsHang(1)).IsFalse();
    }

    [Test]
    public async Task Held_kills_not_read_keep_their_kill_only_after_the_streak_stop()
    {
        await Assert.That(AloneRescore.KeepsUnread(stoppedOnHangs: true, aborted: false)).IsTrue();
        // No worker started for the re-score, or a replacement didn't: nothing confirmed those kills.
        await Assert.That(AloneRescore.KeepsUnread(stoppedOnHangs: false, aborted: false)).IsFalse();
        // Stopped by the user: unscored, as any mutant the run didn't get to.
        await Assert.That(AloneRescore.KeepsUnread(stoppedOnHangs: true, aborted: true)).IsFalse();
    }

    [Test]
    public async Task Each_held_kill_is_read_in_a_worker_no_other_mutant_ran_in()
    {
        // An earlier held mutant's cached failure (or cached value) would decide the next one's verdict, and the
        // alone pass has no clean replay or unreached re-read to catch it, as the shared-failure recheck hasn't.
        await Assert.That(Orchestrator.FreshWorkerEach(Orchestrator.SweepKind.AloneRescore)).IsTrue();
        await Assert.That(Orchestrator.FreshWorkerEach(Orchestrator.SweepKind.SharedFailureRecheck)).IsTrue();
        await Assert.That(Orchestrator.FreshWorkerEach(Orchestrator.SweepKind.Scoring)).IsFalse();
    }

    [Test]
    public async Task The_re_score_reads_the_most_doubtful_first()
    {
        (int Id, bool NoTest, int Margin)[] held = [
            (1, false, 255),
            (2, false, 8),
            (3, true, 0),
            (4, false, 0),
            (5, false, 8)
        ];
        var order = AloneRescore.MostDoubtfulFirst(held, h => h.NoTest, h => h.Margin, h => h.Id).Select(h => h.Id);
        await Assert.That(string.Join(",", order)).IsEqualTo("3,4,2,5,1");
    }

    [Test]
    public async Task The_tally_adds_across_suites_and_says_what_came_of_it()
    {
        var a = new AloneRescoreTally(26, 0, 11, 15, 0, 0, 0);
        var b = new AloneRescoreTally(9, 2, 0, 1, 5, 1, 2);
        var sum = a.Plus(b);
        await Assert.That(sum).IsEqualTo(new AloneRescoreTally(35, 2, 11, 16, 5, 1, 2));
        await Assert.That(a.Outcome).IsEqualTo("11 survived, 15 killed by a failing test, 0 hung again");
        await Assert.That(b.Outcome).Contains("1 left unscored");
        await Assert.That(b.Outcome).Contains($"2 not re-scored, after {AloneRescore.StreakToStop} in a row");
        // Held but never run alone (no worker started): unscored, and said apart from those read.
        var c = new AloneRescoreTally(7, 0, 2, 0, 0, 0, 0, NotRead: 5);
        await Assert.That(c.Read).IsEqualTo(2);
        await Assert.That(c.Outcome).Contains("5 not read alone");
        // A crash of the worker's own, and an under-run of some tests, are neither a failing test nor a hang.
        var d = new AloneRescoreTally(4, 0, 0, 1, 1, 0, 0, Crashed: 1, UnderRan: 1);
        await Assert.That(d.Outcome).IsEqualTo(
            "0 survived, 1 killed by a failing test, 1 hung again, 1 crashed the worker, "
            + "1 killed as some of its tests didn't run");
        await Assert.That(d.Plus(d)).IsEqualTo(new AloneRescoreTally(8, 0, 0, 2, 2, 0, 0, Crashed: 2, UnderRan: 2));
    }

    [Test]
    public async Task Only_kills_that_ran_again_are_said_to_have()
    {
        // Seven held, five in a row hung again alone, two kept their first reading.
        var stopped = new AloneRescoreTally(7, 0, 0, 0, 5, 0, 2);
        await Assert.That(stopped.Read).IsEqualTo(5);
        await Assert.That(stopped.Lead).IsEqualTo("7 hard kill(s) held, 5 re-scored alone");
        await Assert.That(stopped.Row).Contains("5 of them were read again on one lane");
        await Assert.That(stopped.Row).DoesNotContain("each was read again");
        await Assert.That(stopped.Note).DoesNotContain("None was scored from that run");
        await Assert.That(stopped.Note).Contains("5 of them were run again on one lane");
        // All read: the wording stays.
        var all = new AloneRescoreTally(26, 0, 11, 15, 0, 0, 0);
        await Assert.That(all.Lead).IsEqualTo("26 hard kill(s) re-scored alone");
        await Assert.That(all.Row).Contains("each was read again on one lane");
        await Assert.That(all.Note).Contains("None was scored from that run");
    }

    [Test]
    public async Task The_report_says_which_verdicts_were_read_again_alone()
    {
        var scan = new FirstTouchScan(
            new BaselineOutcomeView(
                Passed: 10,
                new RecheckResult(MutantsCovered: 5, Passed: 10, Failed: 0),
                RecheckFile: null),
            pass1: new(), warm: [], cold: [], workers: 1, coldRunMs: 0);
        await Assert.That(TrustNotes.For(audit: null, scan)).IsEmpty();
        var notes = TrustNotes.For(audit: null, scan, alone: new AloneRescoreTally(26, 3, 11, 15, 0, 0, 0));
        await Assert.That(notes).Count().IsEqualTo(1);
        await Assert.That(notes[0]).Contains(
            "26 warm run(s) were hard-killed in a way a busy machine can cause: 3 before any test");
        await Assert.That(notes[0]).Contains("11 survived, 15 killed by a failing test");
    }
}
