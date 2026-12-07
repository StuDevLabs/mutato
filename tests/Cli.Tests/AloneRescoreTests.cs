using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// #858: which warm hard kills are no verdict until read again alone, in what order the re-score reads them, and what
/// the run says about them. Memorizer's eight lanes, each calling its own containers, hard-killed 26 of 43 runs past a
/// 1 s floor at 8x or more their tests' baseline; one lane hard-killed none. #854: timeouts too, since a neighbour's
/// mutant can make them (Aspire's machine-wide mutex, DedicatedThreadPool's spinning workers).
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
    public async Task A_timeout_beside_other_lanes_is_held_on_its_second_reading()
    {
        // #854: the first is requeued to the tail of the sweep, past a squeeze that passes.
        await Assert.That(AloneRescore.HoldsTimeout(cancelled: true, requeuedBefore: false, contended: true)).IsFalse();
        // The requeue times out too, beside the neighbour that may still hold the lock.
        await Assert.That(AloneRescore.HoldsTimeout(cancelled: true, requeuedBefore: true, contended: true)).IsTrue();
        // A deadline guard's kill is never requeued: held on its one reading.
        await Assert.That(AloneRescore.HoldsTimeout(cancelled: false, requeuedBefore: false, contended: true)).IsTrue();
        // One lane: nothing else ran, so the timeout stands.
        await Assert.That(AloneRescore.HoldsTimeout(cancelled: true, requeuedBefore: true, contended: false)).IsFalse();
        await Assert.That(
            AloneRescore.HoldsTimeout(cancelled: false, requeuedBefore: false, contended: false)).IsFalse();
    }

    [Test]
    public async Task A_kill_beside_another_lanes_spin_is_held_at_once_whatever_its_exit()
    {
        // #854: DedicatedThreadPool's spinning mutants aborted (134) on a starved pool's assertion, beside each other.
        await Assert.That(AloneRescore.HoldsHardKill(134, true, true, contended: true, besideSpin: true)).IsTrue();
        await Assert.That(AloneRescore.HoldsHardKill(1, true, true, contended: true, besideSpin: true)).IsTrue();
        // A timeout's first reading too: a requeue can land beside the same spin.
        await Assert.That(AloneRescore.HoldsTimeout(cancelled: true, requeuedBefore: false, contended: true,
            besideSpin: true)).IsTrue();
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
        var order = AloneRescore.MostDoubtfulFirst(held, _ => false, h => h.NoTest, h => h.Margin, h => h.Id).Select(
            h => h.Id);
        await Assert.That(string.Join(",", order)).IsEqualTo("3,4,2,5,1");

        // Beside another lane's spin first (#854), whatever its margin.
        var spun = AloneRescore.MostDoubtfulFirst(held, h => h.Id == 1, h => h.NoTest, h => h.Margin, h => h.Id)
            .Select(h => h.Id);
        await Assert.That(string.Join(",", spun)).IsEqualTo("1,3,4,2,5");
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

        // #854: timeouts and kills beside a spin add up too, and the lead says how many flipped.
        var c = new AloneRescoreTally(4, 0, 3, 0, 1, 0, 0, TimedOut: 3, Spun: 2);
        await Assert.That(a.Plus(c)).IsEqualTo(new AloneRescoreTally(30, 0, 14, 15, 1, 0, 0, 3, 2));
        await Assert.That(c.Lead).IsEqualTo("4 timeout kill(s) re-scored alone, 3 flipped to survived");
        await Assert.That(c.Row).StartsWith("1 hard-killed, 3 timed out or ended by a deadline "
            + "guard (2 of them while another lane's mutant spun the CPU), beside other lanes");
        // A kind with none held isn't named: a guard kill alone says nothing of hard kills.
        var guard = new AloneRescoreTally(1, 0, 0, 0, 1, 0, 0, TimedOut: 1);
        await Assert.That(guard.Row).StartsWith("1 timed out or ended by a deadline guard, beside other lanes");
        await Assert.That(guard.Note).DoesNotContain("hard-killed");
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
            "26 warm run(s) ended in a way a busy machine or a neighbour's mutant can cause: 26 hard-killed (3 before "
            + "any test of theirs started), while other lanes ran");
        await Assert.That(notes[0]).Contains("11 survived, 15 killed by a failing test");
    }
}
