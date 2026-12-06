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
        await Assert.That(a.Outcome).IsEqualTo("11 survived, 15 killed by a failing test, 0 hard-killed again");
        await Assert.That(b.Outcome).Contains("1 left unscored");
        await Assert.That(b.Outcome).Contains($"2 not re-scored, after {AloneRescore.StreakToStop} in a row");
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
