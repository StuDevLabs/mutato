using Microsoft.Extensions.Time.Testing;
using Mutato;
using Mutato.Cli;
using TUnit.Assertions.Enums;

namespace Cli.Tests;

/// <summary>
/// Which warm hard kills are no verdict until read again alone, in what order the re-score reads them, and what
/// the run says about them. Lanes that each call their own containers can hard-kill runs that one lane passes; timeouts
/// too, since a neighbour's mutant can make them (a machine-wide mutex, spinning workers).
/// </summary>
public class AloneRescoreTests
{
    [Test]
    public async Task A_hard_kill_beside_other_lanes_or_before_any_test_is_held()
    {
        // The watchdog ended the run on a test beside other lanes: a busy machine can do that, at any margin.
        await Assert.That(
            AloneRescore.HoldsHardKill(WorkerExit.Overstay, true, true, contended: true)).IsTrue();
        // Silent past the window, or past the ceiling, beside other lanes.
        await Assert.That(AloneRescore.HoldsHardKill(null, true, true, contended: true)).IsTrue();
        // Killed from outside, as a memory cap on a busy machine does.
        await Assert.That(AloneRescore.HoldsHardKill(137, true, true, contended: true)).IsTrue();
        // No test of its own started: nothing ran that could decide it, one lane or many.
        await Assert.That(AloneRescore.HoldsHardKill(null, true, started: false, contended: false)).IsTrue();
        await Assert.That(AloneRescore.HoldsHardKill(WorkerExit.Overstay, true, false, false)).IsTrue();
    }

    [Test]
    public async Task A_hard_kill_alone_or_a_crash_of_its_own_is_a_verdict()
    {
        // One lane, a test running: what --workers 1 scored before stands.
        await Assert.That(AloneRescore.HoldsHardKill(WorkerExit.Overstay, true, true, contended: false))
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
        // The first is requeued to the tail of the sweep, past a squeeze that passes.
        await Assert.That(AloneRescore.HoldsTimeout(cancelled: true, requeuedBefore: false, contended: true)).IsFalse();
        // The requeue times out too, beside the neighbour that may still hold the lock.
        await Assert.That(AloneRescore.HoldsTimeout(cancelled: true, requeuedBefore: true, contended: true)).IsTrue();
        // A deadline guard's kill is held on its first reading: a requeue would run each genuine guard hang to its
        // full budget again, and the alone pass stops on a run of confirmed kills anyway.
        await Assert.That(AloneRescore.HoldsTimeout(cancelled: false, requeuedBefore: false, contended: true)).IsTrue();
        // One lane: nothing else ran, so the timeout stands.
        await Assert.That(AloneRescore.HoldsTimeout(cancelled: true, requeuedBefore: true, contended: false)).IsFalse();
        await Assert.That(
            AloneRescore.HoldsTimeout(cancelled: false, requeuedBefore: false, contended: false)).IsFalse();
    }

    [Test]
    public async Task A_kill_held_for_the_alone_pass_is_no_timeout_on_the_live_tally()
    {
        // The alone pass sends no live updates, so a held kill counted as a timeout or hard kill would stay
        // on the tile whatever the reading alone decided. Held, it is only finished.
        await Assert.That(RunUi.Tallied(MutantStatus.Pending, coopTimeout: true, hardKill: false, guardKill: false))
            .IsEqualTo((false, false, false));
        await Assert.That(RunUi.Tallied(MutantStatus.Pending, coopTimeout: false, hardKill: true, guardKill: false))
            .IsEqualTo((false, false, false));
        await Assert.That(RunUi.Tallied(MutantStatus.Pending, coopTimeout: false, hardKill: false, guardKill: true))
            .IsEqualTo((false, false, false));
        // A timeout that scored Killed counts as one, as before, and so does a deadline guard's kill.
        await Assert.That(RunUi.Tallied(MutantStatus.Killed, coopTimeout: true, hardKill: false, guardKill: false))
            .IsEqualTo((true, false, false));
        await Assert.That(RunUi.Tallied(MutantStatus.Killed, coopTimeout: false, hardKill: true, guardKill: false))
            .IsEqualTo((false, true, false));
        await Assert.That(RunUi.Tallied(MutantStatus.Killed, coopTimeout: false, hardKill: false, guardKill: true))
            .IsEqualTo((false, false, true));
    }

    [Test]
    public async Task A_cooperative_timeout_before_any_test_of_its_own_started_is_never_held()
    {
        // Alone it would come out no verdict (the no-test rule), where its requeue's reading scores the hang Killed:
        // a run that hangs before its first test (RerunDrift's injected hang) must not go unscored for being held.
        await Assert.That(AloneRescore.HoldsTimeout(cancelled: true, requeuedBefore: true, contended: true,
            noTestStarted: true)).IsFalse();
        await Assert.That(AloneRescore.HoldsTimeout(cancelled: true, requeuedBefore: false, contended: true,
            besideSpin: true, noTestStarted: true)).IsFalse();
        // A deadline guard's kill failed a test of its own: a verdict alone too.
        await Assert.That(AloneRescore.HoldsTimeout(cancelled: false, requeuedBefore: false, contended: true,
            noTestStarted: true)).IsTrue();
    }

    [Test]
    public async Task A_kill_beside_another_lanes_spin_is_held_at_once_whatever_its_exit()
    {
        // Spinning mutants abort (134) on a starved pool's assertion, beside each other.
        await Assert.That(AloneRescore.HoldsHardKill(134, true, true, contended: true, besideSpin: true)).IsTrue();
        await Assert.That(AloneRescore.HoldsHardKill(1, true, true, contended: true, besideSpin: true)).IsTrue();
        // A timeout's first reading too: a requeue can land beside the same spin.
        await Assert.That(AloneRescore.HoldsTimeout(cancelled: true, requeuedBefore: false, contended: true,
            besideSpin: true)).IsTrue();
    }

    [Test]
    public async Task Alone_a_run_that_starts_no_test_is_no_verdict_unless_the_worker_crashed()
    {
        // Hard-killed alone before any test of its own started: nothing ran that could decide it.
        await Assert.That(AloneRescore.NoTestAlone(null, prg: true, started: false)).IsTrue();
        await Assert.That(AloneRescore.NoTestAlone(WorkerExit.Overstay, true, false)).IsTrue();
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
    public async Task A_hang_alone_is_told_from_a_crash_of_the_workers_own()
    {
        // Silent past its window, ended by the watchdog, or killed from outside: hung again.
        await Assert.That(AloneRescore.IsHang(null)).IsTrue();
        await Assert.That(AloneRescore.IsHang(WorkerExit.Overstay)).IsTrue();
        await Assert.That(AloneRescore.IsHang(137)).IsTrue();
        // The worker crashed on its own: the mutant's verdict, counted apart.
        await Assert.That(AloneRescore.IsHang(134)).IsFalse();
        await Assert.That(AloneRescore.IsHang(1)).IsFalse();
    }

    [Test]
    public async Task Every_read_alone_that_confirms_the_kill_counts_toward_the_streak_stop()
    {
        // Held kills mostly fail a test once read alone, and resetting the streak on those would read every one. Hung
        // again, killed by a failing test, crashed the worker, ended by a deadline guard: each confirms the kill.
        var streak = new AloneStreak();
        await Assert.That(streak.Read(confirmed: true, exempt: false)).IsFalse();
        await Assert.That(streak.Read(confirmed: true, exempt: false)).IsFalse();
        await Assert.That(streak.Read(confirmed: true, exempt: false)).IsFalse();
        await Assert.That(streak.Read(confirmed: true, exempt: false)).IsFalse();
        await Assert.That(streak.Read(confirmed: true, exempt: false)).IsTrue();

        // Only a survivor, or a read that stays unscored, breaks the run.
        var broken = new AloneStreak();
        for (var i = 0; i < AloneRescore.StreakToStop - 1; i++)
        {
            broken.Read(confirmed: true, exempt: false);
        }
        await Assert.That(broken.Read(confirmed: false, exempt: false)).IsFalse();
        await Assert.That(broken.Read(confirmed: true, exempt: false)).IsFalse();

        // A kill beside another lane's spin neither counts nor breaks it: it is read whatever the streak.
        var spun = new AloneStreak();
        for (var i = 0; i < AloneRescore.StreakToStop - 1; i++)
        {
            spun.Read(confirmed: true, exempt: false);
        }
        await Assert.That(spun.Read(confirmed: true, exempt: true)).IsFalse();
        await Assert.That(spun.Read(confirmed: true, exempt: false)).IsTrue();
    }

    [Test]
    public async Task Held_kills_not_read_are_unconfirmed_only_after_the_streak_stop()
    {
        await Assert.That(AloneRescore.LeavesUnconfirmed(stoppedOnHangs: true, aborted: false)).IsTrue();
        // No worker started for the re-score, or a replacement didn't: the run never got to those kills.
        await Assert.That(AloneRescore.LeavesUnconfirmed(stoppedOnHangs: false, aborted: false)).IsFalse();
        // Stopped by the user: unscored, as any mutant the run didn't get to.
        await Assert.That(AloneRescore.LeavesUnconfirmed(stoppedOnHangs: true, aborted: true)).IsFalse();
    }

    [Test]
    public async Task Each_held_kill_is_read_in_a_worker_no_other_mutant_ran_in()
    {
        // An earlier held mutant's cached failure (or cached value) would decide the next one's verdict, and the
        // alone pass has no clean replay or unreached re-read to catch it, as the shared-failure recheck hasn't.
        await Assert.That(WarmSweep.FreshWorkerEach(SweepKind.AloneRescore)).IsTrue();
        await Assert.That(WarmSweep.FreshWorkerEach(SweepKind.SharedFailureRecheck)).IsTrue();
        await Assert.That(WarmSweep.FreshWorkerEach(SweepKind.Scoring)).IsFalse();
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

        // Beside another lane's spin first, whatever its margin.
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
        await Assert.That(b.Outcome).Contains($"2 left unconfirmed, after {AloneRescore.StreakToStop} in a row");

        // Timeouts and kills beside a spin add up too, and the lead says how many flipped.
        var c = new AloneRescoreTally(4, 0, 3, 0, 1, 0, 0, TimedOut: 3, Spun: 2);
        await Assert.That(a.Plus(c)).IsEqualTo(new AloneRescoreTally(30, 0, 14, 15, 1, 0, 0, TimedOut: 3, Spun: 2));
        await Assert.That(c.Lead).IsEqualTo("4 kill(s) re-scored alone, 3 flipped to survived");
        await Assert.That(c.Row).StartsWith("1 hard-killed, 3 timed out or ended by a deadline "
            + "guard (2 of them while another lane's mutant spun the CPU), beside other lanes");
        // A kind with none held isn't named: a guard kill alone says nothing of hard kills.
        var guard = new AloneRescoreTally(1, 0, 0, 0, 1, 0, 0, TimedOut: 1);
        await Assert.That(guard.Row).StartsWith("1 timed out or ended by a deadline guard, beside other lanes");
        await Assert.That(TrustNotes.Alone(guard).Facts[0].Value).IsEqualTo("1 timeout, while other mutants ran");
        // With one lane, only kills before any test started are held: nothing says other lanes ran.
        var oneLane = new AloneRescoreTally(2, 2, 0, 0, 2, 0, 0);
        await Assert.That(oneLane.Row).StartsWith("2 hard-killed (2 before any test of theirs started); each was read");
        await Assert.That(oneLane.Row).DoesNotContain("other lanes");
        await Assert.That(TrustNotes.Alone(oneLane).Facts[0].Value).IsEqualTo(
            "2 forced stops, before any of their tests started");
        // Some of each: the lanes are the rest's.
        var mixed = new AloneRescoreTally(3, 1, 0, 0, 3, 0, 0, TimedOut: 1);
        await Assert.That(mixed.Row).StartsWith("2 hard-killed (1 before any test of theirs started), 1 timed out or "
            + "ended by a deadline guard, the rest beside other lanes");
        // Held but never run alone (no worker started): unscored, and said apart from those read.
        var e = new AloneRescoreTally(7, 0, 2, 0, 0, 0, 0, NotRead: 5);
        await Assert.That(e.Read).IsEqualTo(2);
        await Assert.That(e.Outcome).Contains("5 not read alone");
        await Assert.That(TrustNotes.Alone(e).Facts).Contains(
            new TrustFact("Not re-run", "5, the run stopped or no worker started for them: no verdict"));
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
        // Seven held, five in a row killed again alone, two left unconfirmed.
        var stopped = new AloneRescoreTally(7, 0, 0, 0, 5, 0, 2);
        await Assert.That(stopped.Read).IsEqualTo(5);
        await Assert.That(stopped.Lead).IsEqualTo("7 kill(s) held, 5 re-scored alone, 0 flipped to survived");
        await Assert.That(stopped.Row).Contains("5 of them were read again on one lane");
        await Assert.That(stopped.Row).DoesNotContain("each was read again");
        var note = TrustNotes.Alone(stopped);
        await Assert.That(note.Title).IsEqualTo("7 kills held, 5 checked again on their own");
        await Assert.That(note.Facts.Skip(1)).IsEquivalentTo(new TrustFact[]
        {
            new("Re-run alone", "5: 0 survived, 5 killed again"),
            new("Not confirmed",
                $"2: the re-runs stopped after {AloneRescore.StreakToStop} in a row were killed again"),
        });
        await Assert.That(note.Effect).Contains("out of the score");
        // No caution even when a re-run survived: the doubtful ones are already out of the score.
        await Assert.That(TrustNotes.Alone(new AloneRescoreTally(8, 0, 1, 0, 5, 0, 2)).Caution).IsFalse();
        // All read: the wording stays.
        var all = new AloneRescoreTally(26, 0, 11, 15, 0, 0, 0);
        await Assert.That(all.Lead).IsEqualTo("26 kill(s) re-scored alone, 11 flipped to survived");
        await Assert.That(all.Row).Contains("each was read again on one lane");
        await Assert.That(TrustNotes.Alone(all).Facts).Contains(
            new TrustFact("Re-run alone", "26: 11 survived, 15 killed again"));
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
        await Assert.That(notes[0].Title).IsEqualTo("26 kills checked again on their own");
        await Assert.That(notes[0].Facts).IsEquivalentTo(new TrustFact[]
        {
            new("Stopped by", "26 forced stops, 3 before any of their tests started, the rest while other mutants ran"),
            new("Re-run alone", "26: 11 survived, 15 killed again"),
        });
        // Every one was read alone, so no verdict on the page rests on the first reading.
        await Assert.That(notes[0].Caution).IsFalse();
    }

    [Test]
    public async Task Alone_re_score_orders_the_held_kills_trigger_test_first()
    {
        Mutant Mut(int id) => new()
        {
            Id = id,
            DeclaringType = "T",
            MethodName = "M",
            Operator = "Arithmetic",
            Symbol = "+ -> -",
            Source = new SourceInfo("A.cs", id, 1, id, 2, "x + 1"),
        };

        var m1 = Mut(1);
        var m2 = Mut(2);
        var m3 = Mut(3);
        var killed = new Verdict(MutantStatus.Killed, 100, "timeout");
        HeldKill[] held =
        [
            new(m1, Envelope: 1000, NoTest: false, Margin: 4, killed, Hard: true, TriggerTest: "SlowTrigger"),
            new(m2, Envelope: 1000, NoTest: false, Margin: 4, killed, Hard: false, TriggerTest: null),
            new(m3, Envelope: 1000, NoTest: false, Margin: 4, killed, Hard: true, TriggerTest: ""),
        ];

        var order = Rechecks.AloneTestOrder(held);
        await Assert.That(order.Keys).IsEquivalentTo([1]);
        await Assert.That(order[1]).IsEquivalentTo(["SlowTrigger"]);

        var dir = Directory.CreateTempSubdirectory("mutato-alone-order-");
        try
        {
            var fakeTests = Path.Combine(dir.FullName, "Fake.Tests.dll");
            File.WriteAllBytes(fakeTests, []);
            using var pool = new WorkerPool(fakeTests, typeof(WorkerPool).Assembly.Location, host: null,
                selection: null, new FakeTimeProvider());

            var coverage = new CoverageData(
                new Dictionary<int, string[]>
                {
                    [1] = ["Fast", "Medium", "SlowTrigger"],
                    [2] = ["Fast", "Medium", "SlowTrigger"],
                },
                new Dictionary<string, double> { ["Fast"] = 5, ["Medium"] = 20, ["SlowTrigger"] = 500 },
                new Dictionary<string, double>());

            var sweep = new WarmSweep(pool, new PlainRunUi(new FakeTimeProvider()), coverage, [m1, m2],
                timeoutSec: 10, suiteWallMs: 525, CancellationToken.None, new VerdictLedger(),
                SweepKind.AloneRescore, knownKillers: order);

            await Assert.That(sweep.CoveringOf(m1))
                .IsEquivalentTo(["SlowTrigger", "Fast", "Medium"], CollectionOrdering.Matching);
            await Assert.That(sweep.CoveringOf(m2))
                .IsEquivalentTo(["Fast", "Medium", "SlowTrigger"], CollectionOrdering.Matching);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
