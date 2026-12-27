namespace Cli.Tests.Scenarios;

/// <summary>What the sweep left in doubt is read again once no lane and no cold run is left to disturb it.</summary>
public class AfterSweepTests
{
    [Test]
    public async Task A_held_timeout_survives_if_it_passes_alone_and_is_killed_if_it_hangs_again()
    {
        var s = new SweepScenario { Lanes = 2 };
        var squeezed = s.Mutant("Squeezed");
        var loop = s.Mutant("Loop");
        s.Test("Runs").Covers(squeezed, loop)
            .TimesOut(when: run => run.Is(squeezed) && run.Attempt <= 2)
            .TimesOut(when: run => run.Is(loop));

        await s.ReadsToTheEnd("""
            worker 1: Squeezed → Runs timed out
            worker 1: Loop → Runs timed out
            worker 1: Squeezed → Runs timed out
            worker 1: Loop → Runs timed out
            worker 2: Squeezed → Runs passed
            worker 3: Loop → Runs timed out
            Squeezed: survived (warm lane, re-scored alone after a timeout kill beside other lanes or before any test started)
            Loop: killed, cooperative timeout (warm lane, re-scored alone after a timeout kill beside other lanes or before any test started)
            """);
    }

    [Test]
    public async Task A_held_kill_runs_the_test_it_hung_in_first()
    {
        var s = new SweepScenario { Lanes = 2 };
        var stuck = s.Mutant("Stuck");
        s.Test("Quick", ms: 1).Covers(stuck);
        s.Test("Waits").Covers(stuck).Overstays(when: run => run.Is(stuck));

        await s.ReadsToTheEnd("""
            worker 1: Stuck → Quick passed, Waits overstayed
            worker 2: Stuck → Waits overstayed
            Stuck: killed, hard-killed past its budget (warm lane, re-scored alone after a timeout kill beside other lanes or before any test started)
            """);
    }

    [Test]
    public async Task Once_enough_held_kills_in_a_row_are_killed_again_the_rest_are_left_unconfirmed()
    {
        var s = new SweepScenario { Lanes = 2 };
        var mutants = Enumerable.Range(1, AloneRescore.StreakToStop + 2).Select(i => s.Mutant($"M{i}")).ToArray();
        s.Test("Waits").Covers(mutants).FailsAtDeadline(when: run => !run.Unmutated);

        const string alone = "(warm lane, re-scored alone after a timeout kill beside other lanes or before any test started)";
        await s.ReadsToTheEnd($"""
            worker 1: M1 → Waits failed at a deadline
            worker 1: M2 → Waits failed at a deadline
            worker 1: M3 → Waits failed at a deadline
            worker 1: M4 → Waits failed at a deadline
            worker 1: M5 → Waits failed at a deadline
            worker 1: M6 → Waits failed at a deadline
            worker 1: M7 → Waits failed at a deadline
            worker 2: M1 → Waits failed at a deadline
            worker 3: M2 → Waits failed at a deadline
            worker 4: M3 → Waits failed at a deadline
            worker 5: M4 → Waits failed at a deadline
            worker 6: M5 → Waits failed at a deadline
            M1: killed by Waits {alone}
            M2: killed by Waits {alone}
            M3: killed by Waits {alone}
            M4: killed by Waits {alone}
            M5: killed by Waits {alone}
            M6: killed by Waits (warm lane), unconfirmed
            M7: killed by Waits (warm lane), unconfirmed
            """);
    }

    [Test]
    public async Task A_mutant_no_test_starts_for_alone_either_is_unscored()
    {
        var s = new SweepScenario();
        var other = s.Mutant("Other");
        var unlucky = s.Mutant("Unlucky");
        s.Test("Never_starts").Covers(other, unlucky);
        s.Suite.SetUpHangs = m => m == unlucky;

        await s.ReadsToTheEnd("""
            worker 1: Other → Never_starts passed
            worker 1: Unlucky → hung in the suite's set-up
            worker 2: Unlucky → hung in the suite's set-up
            Other: survived (warm lane)
            Unlucky: unscored (warm lane, re-scored alone after a timeout kill beside other lanes or before any test started)
            """);
    }

    [Test]
    public async Task When_a_repeated_failure_turns_out_to_be_a_leftover_the_kills_taken_on_it_are_read_again()
    {
        var s = new SweepScenario { ChecksRepeatedFailures = true };
        var leaker = s.Mutant("Leaker");
        var one = s.Mutant("One", file: "One.cs");
        var two = s.Mutant("Two", file: "Two.cs");
        s.Test("Leaks").Covers(leaker);
        // The leftover reaches the console only while a mutant is active, so a clean replay can't see it.
        s.Test("Reads_console").Covers(one, two).Fails(when: run => run.After(leaker) && !run.Unmutated);

        await s.ReadsToTheEnd("""
            worker 1: Leaker → Leaks passed
            worker 1: One → Reads_console failed
            worker 1: no mutant → Reads_console passed
            worker 1: Two → Reads_console failed
            worker 1: no mutant → Reads_console passed
            worker 2: Two → Reads_console passed
            worker 3: One → Reads_console passed
            Leaker: survived (warm lane)
            One: survived (fresh worker, re-decided after failing word for word as another mutant's kill did)
            Two: survived (fresh worker, re-decided after failing word for word as another mutant's kill did)
            """);
    }

    [Test]
    public async Task A_warm_first_mutant_that_passes_then_still_owes_its_cold_run()
    {
        var s = new SweepScenario { ChecksRepeatedFailures = true };
        var leaker = s.Mutant("Leaker");
        var one = s.Mutant("One", file: "One.cs");
        var two = s.Mutant("Two", file: "Two.cs");
        one.TypeInitFirst = true;
        s.Test("Leaks").Covers(leaker);
        s.Test("Reads_console").Covers(one, two).Fails(when: run => run.After(leaker) && !run.Unmutated);
        // It uses what One's type initializer built, which its coverage can't say.
        s.Test("Uses_the_type").Covers(two).Fails(when: run => run.Is(one));

        await s.ReadsToTheEnd("""
            worker 1: Leaker → Leaks passed
            worker 1: One → Reads_console failed
            worker 1: no mutant → Reads_console passed
            worker 1: Two → Reads_console failed
            worker 1: no mutant → Reads_console passed
            worker 2: Two → Reads_console passed, Uses_the_type passed
            worker 3: One → Reads_console passed
            cold run: One → Leaks passed without running the mutant's code, Reads_console passed, Uses_the_type failed
            Leaker: survived (warm lane)
            One: killed by Uses_the_type (cold run)
            Two: survived (fresh worker, re-decided after failing word for word as another mutant's kill did)
            """);
    }

    [Test]
    public async Task A_held_first_touch_kill_is_read_alone_in_its_files_order()
    {
        var s = new SweepScenario { Lanes = 2 };
        var table = s.Mutant("Table");
        var other = s.Mutant("Other");
        table.FirstTouchLeftWarm = true;
        s.Test("Fills_table", ms: 1).Covers(table);
        s.Test("Waits_on_table").Covers(other)
            .FailsAtDeadline(when: run => run.Is(table) && run.After("Fills_table"));

        await s.ReadsToTheEnd("""
            worker 1: Table → Fills_table passed
            worker 2: Table → Fills_table passed, Waits_on_table failed at a deadline
            worker 3: no mutant → Waits_on_table passed
            worker 3: no mutant → Waits_on_table passed
            worker 4: no mutant → Fills_table passed, Waits_on_table passed
            worker 5: no mutant → Waits_on_table passed
            worker 5: no mutant → Waits_on_table passed
            worker 5: Other → Waits_on_table passed
            worker 6: Table → Fills_table passed, Waits_on_table failed at a deadline
            Table: killed by Waits_on_table (warm lane, re-scored alone after a timeout kill beside other lanes or before any test started)
            Other: survived (warm lane)
            """);
    }

    [Test]
    public async Task What_a_warm_worker_could_not_settle_the_whole_suite_does()
    {
        var s = new SweepScenario();
        var breaker = s.Mutant("Breaker");
        var victim = s.Mutant("Victim");
        var constant = s.Mutant("Constant");
        constant.Cold = true;
        s.Test("Fills_cache").Covers(breaker);
        s.Test("Reads_cache").Covers(victim).Fails(when: run => run.After(breaker) || run.Is(constant));

        await s.ReadsToTheEnd("""
            worker 1: Breaker → Fills_cache passed
            worker 1: Victim → Reads_cache failed
            worker 1: no mutant → Reads_cache failed
            worker 2: Victim → Reads_cache passed
            cold run: Constant → Fills_cache passed without running the mutant's code, Reads_cache failed
            cold run: Victim → Fills_cache passed without running the mutant's code, Reads_cache passed
            Breaker: survived (warm lane)
            Victim: survived (cold run)
            Constant: killed by Reads_cache (cold run)
            """);
    }
}

/// <summary>Kills by a test that also fails, the same way, with no mutant active.</summary>
public class UnstableTestTests
{
    // Down, up, down with no mutant active: the clean replay, then the two runs that ask whether it can be believed.
    private static SimulatedTest CallsAService(SweepScenario s) =>
        s.Test("Calls_service").Fails(when: run => run.Unmutated && run.Attempt != 2, "service unavailable");

    [Test]
    public async Task Another_test_that_kills_the_mutant_decides_it()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        var next = s.Mutant("Next");
        CallsAService(s).Covers(guard, next).Fails(when: run => run.Is(guard), "service unavailable");
        s.Test("Rejects_null", ms: 50).Covers(guard).Fails(when: run => run.Is(guard));

        await s.ReadsToTheEnd("""
            worker 1: Guard → Calls_service failed
            worker 1: no mutant → Calls_service failed
            worker 2: no mutant → Calls_service passed
            worker 2: no mutant → Calls_service failed
            worker 3: Next → Calls_service passed
            worker 4: Guard → Rejects_null failed
            Guard: killed by Rejects_null (fresh worker, re-decided without a test that also fails with no mutant active)
            Next: survived (warm lane)
            """);
    }

    [Test]
    public async Task With_no_other_it_survives_if_the_test_ever_passes_with_it()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        var next = s.Mutant("Next");
        CallsAService(s)
            .Covers(guard, next)
            .Fails(when: run => run.Is(guard) && run.Attempt == 1, "service unavailable");

        await s.ReadsToTheEnd("""
            worker 1: Guard → Calls_service failed
            worker 1: no mutant → Calls_service failed
            worker 2: no mutant → Calls_service passed
            worker 2: no mutant → Calls_service failed
            worker 3: Next → Calls_service passed
            worker 4, started with Guard: Guard → Calls_service passed
            Guard: survived (fresh worker, re-decided after the test that killed it also failed with no mutant active)
            Next: survived (warm lane)
            """);
    }

    [Test]
    public async Task The_test_of_the_last_kill_is_asked_whether_it_can_be_believed_too()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        CallsAService(s)
            .Covers(guard)
            .Fails(when: run => run.Is(guard) && run.Attempt == 1, "service unavailable");

        await s.ReadsToTheEnd("""
            worker 1: Guard → Calls_service failed
            worker 1: no mutant → Calls_service failed
            worker 2: no mutant → Calls_service passed
            worker 3: no mutant → Calls_service failed
            worker 4, started with Guard: Guard → Calls_service passed
            Guard: survived (fresh worker, re-decided after the test that killed it also failed with no mutant active)
            """);
    }

    [Test]
    public async Task The_last_kill_stands_if_its_mutant_broke_the_worker_and_the_test_passes_without_it()
    {
        var s = new SweepScenario();
        var breaker = s.Mutant("Breaker");
        s.Test("Reads_cache").Covers(breaker).Fails(when: run => run.Is(breaker) || run.After(breaker));

        await s.ReadsToTheEnd("""
            worker 1: Breaker → Reads_cache failed
            worker 1: no mutant → Reads_cache failed
            worker 2: no mutant → Reads_cache passed
            worker 3: no mutant → Reads_cache passed
            Breaker: killed by Reads_cache (warm lane)
            """);
    }

    [Test]
    public async Task And_is_unconfirmed_if_the_test_fails_with_it_and_without_it()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        var next = s.Mutant("Next");
        CallsAService(s).Covers(guard, next).Fails(when: run => run.Is(guard), "service unavailable");

        await s.ReadsToTheEnd("""
            worker 1: Guard → Calls_service failed
            worker 1: no mutant → Calls_service failed
            worker 2: no mutant → Calls_service passed
            worker 2: no mutant → Calls_service failed
            worker 3: Next → Calls_service passed
            worker 4, started with Guard: Guard → Calls_service failed
            worker 5: no mutant → Calls_service failed
            Guard: killed by Calls_service (warm lane), unconfirmed
            Next: survived (warm lane)
            """);
    }

    [Test]
    public async Task A_first_touch_kill_is_weighed_on_the_test_that_made_it_though_that_does_not_cover_it()
    {
        var s = new SweepScenario();
        var table = s.Mutant("Table");
        var guard = s.Mutant("Guard");
        var next = s.Mutant("Next");
        table.FirstTouchLeftWarm = true;
        s.Test("Fills_table", ms: 1).Covers(table);
        // With no mutant active it passes for Table's reading, and is down by the time Guard is read.
        s.Test("Calls_service").Covers(guard, next)
            .Fails(when: run => run.Is(table) || run.Is(guard), "service unavailable")
            .Fails(when: run => run.Unmutated && run.Attempt is not (1 or 2 or 5), "service unavailable");

        await s.ReadsToTheEnd("""
            worker 1: Table → Fills_table passed
            worker 2: Table → Fills_table passed, Calls_service failed
            worker 2: no mutant → Calls_service passed
            worker 3: no mutant → Fills_table passed, Calls_service passed
            worker 2: Guard → Calls_service failed
            worker 2: no mutant → Calls_service failed
            worker 4: Guard → Calls_service failed
            worker 4: no mutant → Calls_service failed
            worker 5: no mutant → Calls_service passed
            worker 5: no mutant → Calls_service failed
            worker 6: Next → Calls_service passed
            worker 7: Table → Fills_table passed
            worker 8, started with Table: Table → Fills_table passed, Calls_service failed
            worker 9: no mutant → Fills_table passed, Calls_service failed
            worker 10, started with Guard: Guard → Calls_service failed
            worker 11: no mutant → Calls_service failed
            Table: killed by Calls_service (fresh worker, a first-touch survivor left warm read a second time with its file's tests), unconfirmed
            Guard: killed by Calls_service (fresh worker, re-decided after its failing test failed again with no mutant active), unconfirmed
            Next: survived (warm lane)
            """);
    }

    [Test]
    public async Task A_first_touch_kill_it_made_is_decided_on_the_rest_of_the_files_tests()
    {
        var s = new SweepScenario();
        var table = s.Mutant("Table");
        var guard = s.Mutant("Guard");
        var next = s.Mutant("Next");
        table.FirstTouchLeftWarm = true;
        s.Test("Fills_table", ms: 1).Covers(table);
        s.Test("Calls_service", ms: 2).Covers(guard, next)
            .Fails(when: run => run.Is(guard) || (run.Is(table) && run.Attempt == 1), "service unavailable")
            .Fails(when: run => run.Unmutated && run.Attempt is not (1 or 2 or 5), "service unavailable");
        s.Test("Reads_table", ms: 3).Covers(next).Fails(when: run => run.Is(table));

        await s.ReadsToTheEnd("""
            worker 1: Table → Fills_table passed
            worker 2: Table → Fills_table passed, Calls_service failed
            worker 2: no mutant → Calls_service passed
            worker 3: no mutant → Fills_table passed, Calls_service passed, Reads_table passed
            worker 2: Guard → Calls_service failed
            worker 2: no mutant → Calls_service failed
            worker 4: Guard → Calls_service failed
            worker 4: no mutant → Calls_service failed
            worker 5: no mutant → Calls_service passed
            worker 5: no mutant → Calls_service failed
            worker 6: Next → Calls_service passed, Reads_table passed
            worker 7: Table → Fills_table passed, Reads_table failed
            worker 8: no mutant → Fills_table passed, Reads_table passed
            worker 9, started with Guard: Guard → Calls_service failed
            worker 10: no mutant → Calls_service failed
            Table: killed by Reads_table (fresh worker, re-decided without a test that also fails with no mutant active)
            Guard: killed by Calls_service (fresh worker, re-decided after its failing test failed again with no mutant active), unconfirmed
            Next: survived (warm lane)
            """);
    }

    [Test]
    public async Task A_test_that_fails_without_the_one_left_out_does_not_kill_it()
    {
        var s = new SweepScenario();
        var table = s.Mutant("Table");
        var guard = s.Mutant("Guard");
        var next = s.Mutant("Next");
        table.FirstTouchLeftWarm = true;
        s.Test("Fills_table", ms: 1).Covers(table);
        s.Test("Calls_service", ms: 2).Covers(guard, next)
            .Fails(when: run => run.Is(guard) || (run.Is(table) && run.Attempt == 1), "service unavailable")
            .Fails(when: run => run.Unmutated && run.Attempt is not (1 or 2 or 5), "service unavailable");
        s.Test("Needs_service", ms: 3).Covers(next).Fails(when: run => !run.After("Calls_service"));

        await s.ReadsToTheEnd("""
            worker 1: Table → Fills_table passed
            worker 2: Table → Fills_table passed, Calls_service failed
            worker 2: no mutant → Calls_service passed
            worker 3: no mutant → Fills_table passed, Calls_service passed, Needs_service passed
            worker 2: Guard → Calls_service failed
            worker 2: no mutant → Calls_service failed
            worker 4: Guard → Calls_service failed
            worker 4: no mutant → Calls_service failed
            worker 5: no mutant → Calls_service passed
            worker 5: no mutant → Calls_service failed
            worker 6: Next → Calls_service passed, Needs_service passed
            worker 7: Table → Fills_table passed, Needs_service failed
            worker 8: no mutant → Fills_table passed, Needs_service failed
            worker 9, started with Guard: Guard → Calls_service failed
            worker 10: no mutant → Calls_service failed
            Table: killed by Calls_service (fresh worker, a first-touch survivor left warm read a second time with its file's tests), unconfirmed
            Guard: killed by Calls_service (fresh worker, re-decided after its failing test failed again with no mutant active), unconfirmed
            Next: survived (warm lane)
            """);
    }

    [Test]
    public async Task A_type_initializers_mutant_is_decided_on_the_whole_suite()
    {
        var s = new SweepScenario();
        var one = s.Mutant("One");
        var guard = s.Mutant("Guard");
        var next = s.Mutant("Next");
        one.TypeInitFirst = true;
        s.Test("Calls_service").Covers(one, guard, next)
            .Fails(when: run => run.Is(one) && run.Attempt == 1, "service unavailable")
            .Fails(when: run => run.Is(guard), "service unavailable")
            .Fails(when: run => run.Unmutated && run.Attempt is not (1 or 4), "service unavailable");
        // It uses what One's type initializer built, which its coverage can't say.
        s.Test("Uses_the_type").Covers(next).Fails(when: run => run.Is(one));

        await s.ReadsToTheEnd("""
            worker 1: One → Calls_service failed
            worker 1: no mutant → Calls_service passed
            worker 1: Guard → Calls_service failed
            worker 1: no mutant → Calls_service failed
            worker 2: Guard → Calls_service failed
            worker 2: no mutant → Calls_service failed
            worker 3: no mutant → Calls_service passed
            worker 3: no mutant → Calls_service failed
            worker 4: Next → Calls_service passed, Uses_the_type passed
            worker 5, started with One: One → Uses_the_type failed
            worker 6: no mutant → Uses_the_type passed
            worker 7, started with Guard: Guard → Calls_service failed
            worker 8: no mutant → Calls_service failed
            One: killed by Uses_the_type (fresh worker, re-decided without a test that also fails with no mutant active)
            Guard: killed by Calls_service (fresh worker, re-decided after its failing test failed again with no mutant active), unconfirmed
            Next: survived (warm lane)
            """);
    }

    [Test]
    public async Task Nor_does_it_kill_a_type_initializers_mutant()
    {
        var s = new SweepScenario();
        var one = s.Mutant("One");
        var guard = s.Mutant("Guard");
        var next = s.Mutant("Next");
        one.TypeInitFirst = true;
        s.Test("Calls_service", ms: 1).Covers(one, guard, next)
            .Fails(when: run => run.Is(one) && run.Attempt <= 2, "service unavailable")
            .Fails(when: run => run.Is(guard), "service unavailable")
            .Fails(when: run => run.Unmutated && run.Attempt is not (1 or 4), "service unavailable");
        s.Test("Needs_service", ms: 2).Covers(next).Fails(when: run => !run.After("Calls_service"));

        await s.ReadsToTheEnd("""
            worker 1: One → Calls_service failed
            worker 1: no mutant → Calls_service passed
            worker 1: Guard → Calls_service failed
            worker 1: no mutant → Calls_service failed
            worker 2: Guard → Calls_service failed
            worker 2: no mutant → Calls_service failed
            worker 3: no mutant → Calls_service passed
            worker 3: no mutant → Calls_service failed
            worker 4: Next → Calls_service passed, Needs_service passed
            worker 5, started with One: One → Needs_service failed
            worker 6: no mutant → Needs_service failed
            worker 7, started with Guard: Guard → Calls_service failed
            worker 8: no mutant → Calls_service failed
            One: killed by Calls_service (warm lane), unconfirmed
            Guard: killed by Calls_service (fresh worker, re-decided after its failing test failed again with no mutant active), unconfirmed
            Next: survived (warm lane)
            """);
    }
}

/// <summary>Kills on a snapshot file, which another process running the same test can cause, and survivors one could
/// have hidden.</summary>
public class SnapshotKillTests
{
    [Test]
    public async Task A_kill_on_a_snapshot_file_stands_if_its_test_fails_alone()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        s.Test("Matches_snapshot").Covers(guard).FailsOnSnapshot("Out.received.txt", when: run => run.Is(guard));

        await s.ReadsToTheEnd("""
            worker 1: Guard → Matches_snapshot failed on Out.received.txt
            worker 1: no mutant → Matches_snapshot passed
            worker 2: Guard → Matches_snapshot failed on Out.received.txt
            Guard: killed by Matches_snapshot (warm lane), to be read again alone
            """);
    }

    [Test]
    public async Task A_kill_on_a_file_another_process_wrote_does_not()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        s.Test("Matches_snapshot").Covers(guard)
            .FailsOnSnapshot("Out.received.txt", when: run => run.Is(guard) && run.Attempt == 1);

        await s.ReadsToTheEnd("""
            worker 1: Guard → Matches_snapshot failed on Out.received.txt
            worker 1: no mutant → Matches_snapshot passed
            worker 2: Guard → Matches_snapshot passed
            worker 3: Guard → Matches_snapshot passed
            Guard: survived (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            """);
    }

    [Test]
    public async Task A_survivor_of_a_test_that_writes_one_runs_it_again_alone()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        var hidden = s.Mutant("Hidden");
        s.Test("Matches_snapshot").Covers(guard, hidden)
            .FailsOnSnapshot("Out.received.txt", when: run => run.Is(guard) || (run.Is(hidden) && run.Attempt == 2));

        await s.ReadsToTheEnd("""
            worker 1: Guard → Matches_snapshot failed on Out.received.txt
            worker 1: no mutant → Matches_snapshot passed
            worker 1: Hidden → Matches_snapshot passed
            worker 2: Guard → Matches_snapshot failed on Out.received.txt
            worker 3: no mutant → Matches_snapshot passed
            worker 4: no mutant → Matches_snapshot passed
            worker 5: Hidden → Matches_snapshot failed on Out.received.txt
            Guard: killed by Matches_snapshot (warm lane), to be read again alone
            Hidden: killed by Matches_snapshot (cold run, run again alone after passing a test that writes a snapshot file)
            """);
    }

    [Test]
    public async Task One_whose_worker_died_after_the_kill_read_alone_before_it_is_read_alone_in_another()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        var trim = s.Mutant("Trim");
        s.Test("Matches_snapshot").Covers(guard, trim)
            .FailsOnSnapshot("Out.received.txt", when: run => !run.Unmutated)
            .CrashesItsWorkerLater(when: run => run.Is(guard) && run.Attempt == 2);

        await s.ReadsToTheEnd("""
            worker 1: Guard → Matches_snapshot failed on Out.received.txt
            worker 1: no mutant → Matches_snapshot passed
            worker 1: Trim → Matches_snapshot failed on Out.received.txt
            worker 1: no mutant → Matches_snapshot passed
            worker 2: Guard → Matches_snapshot failed on Out.received.txt
            worker 2: Trim → the worker was gone
            worker 3: Trim → Matches_snapshot failed on Out.received.txt
            Guard: killed by Matches_snapshot (warm lane), to be read again alone
            Trim: killed by Matches_snapshot (warm lane), to be read again alone
            """);
    }

    [Test]
    public async Task A_first_touch_kill_on_one_is_read_again_with_its_files_tests()
    {
        var s = new SweepScenario();
        var table = s.Mutant("Table");
        var other = s.Mutant("Other");
        table.FirstTouchLeftWarm = true;
        s.Test("Fills_table", ms: 1).Covers(table);
        s.Test("Shared", ms: 2).Covers(other)
            .FailsOnSnapshot("Out.received.txt", when: run => run.Is(table) && run.Attempt == 1);
        s.Test("Reads_table", ms: 3).Covers(other).Fails(when: run => run.Is(table));

        await s.ReadsToTheEnd("""
            worker 1: Table → Fills_table passed
            worker 2: Table → Fills_table passed, Shared failed on Out.received.txt
            worker 2: no mutant → Shared passed
            worker 3: no mutant → Fills_table passed, Shared passed, Reads_table passed
            worker 2: Other → Shared passed, Reads_table passed
            worker 4: Table → Shared passed without running the mutant's code
            worker 5: Table → Fills_table passed, Shared passed without running the mutant's code, Reads_table failed
            worker 6: no mutant → Shared passed
            worker 7: no mutant → Shared passed
            worker 8: Other → Shared passed
            Table: killed by Reads_table (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            Other: survived (warm lane)
            """);
    }

    [Test]
    public async Task One_that_only_fails_after_an_earlier_one_in_the_same_worker_does_not_stand()
    {
        var s = new SweepScenario();
        var breaker = s.Mutant("Breaker");
        var victim = s.Mutant("Victim");
        s.Test("Matches_snapshot").Covers(breaker, victim)
            .FailsOnSnapshot("Out.received.txt",
                when: run => run.Is(breaker) || run.After(breaker) || (run.Is(victim) && run.Attempt == 1));

        await s.ReadsToTheEnd("""
            worker 1: Breaker → Matches_snapshot failed on Out.received.txt
            worker 1: no mutant → Matches_snapshot failed on Out.received.txt
            worker 2: no mutant → Matches_snapshot passed
            worker 2: no mutant → Matches_snapshot passed
            worker 2: Victim → Matches_snapshot failed on Out.received.txt
            worker 2: no mutant → Matches_snapshot passed
            worker 3: Breaker → Matches_snapshot failed on Out.received.txt
            worker 3: Victim → Matches_snapshot failed on Out.received.txt
            worker 3: no mutant → Matches_snapshot failed on Out.received.txt
            worker 4: Victim → Matches_snapshot passed
            worker 5: Victim → Matches_snapshot passed
            Breaker: killed by Matches_snapshot (warm lane), to be read again alone
            Victim: survived (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            """);
    }

    [Test]
    public async Task A_test_an_earlier_one_broke_does_not_kill_the_next_one_left()
    {
        var s = new SweepScenario();
        var breaker = s.Mutant("Breaker");
        var victim = s.Mutant("Victim");
        s.Test("Matches_snapshot", ms: 1).Covers(breaker, victim)
            .FailsOnSnapshot("Out.received.txt", when: run => !run.Unmutated && run.Attempt == 1);
        s.Test("Reads_cache", ms: 2).Covers(breaker, victim)
            .Fails(when: run => run.Is(breaker) || run.After(breaker));

        await s.ReadsToTheEnd("""
            worker 1: Breaker → Matches_snapshot failed on Out.received.txt
            worker 1: no mutant → Matches_snapshot passed
            worker 1: Victim → Matches_snapshot failed on Out.received.txt
            worker 1: no mutant → Matches_snapshot passed
            worker 2: Breaker → Matches_snapshot passed
            worker 2: Victim → Matches_snapshot passed
            worker 3: Breaker → Matches_snapshot passed, Reads_cache failed
            worker 3: no mutant → Reads_cache failed
            worker 4: no mutant → Reads_cache passed
            worker 4: no mutant → Reads_cache passed
            worker 4: Victim → Matches_snapshot passed, Reads_cache passed
            Breaker: killed by Reads_cache (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            Victim: survived (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            """);
    }

    [Test]
    public async Task One_left_that_fails_a_test_an_earlier_survivor_broke_is_decided_by_the_whole_suite()
    {
        var s = new SweepScenario();
        var breaker = s.Mutant("Breaker");
        var victim = s.Mutant("Victim");
        s.Test("Matches_snapshot", ms: 1).Covers(breaker, victim)
            .FailsOnSnapshot("Out.received.txt", when: run => !run.Unmutated && run.Attempt == 1);
        s.Test("Reads_cache", ms: 2).Covers(breaker, victim)
            .Fails(when: run => run.After(breaker) && !run.Is(breaker));

        await s.ReadsToTheEnd("""
            worker 1: Breaker → Matches_snapshot failed on Out.received.txt
            worker 1: no mutant → Matches_snapshot passed
            worker 1: Victim → Matches_snapshot failed on Out.received.txt
            worker 1: no mutant → Matches_snapshot passed
            worker 2: Breaker → Matches_snapshot passed
            worker 2: Victim → Matches_snapshot passed
            worker 3: Breaker → Matches_snapshot passed, Reads_cache passed
            worker 3: Victim → Matches_snapshot passed, Reads_cache failed
            worker 3: no mutant → Reads_cache failed
            worker 4: Victim → Matches_snapshot passed, Reads_cache passed
            cold run: Victim → Matches_snapshot passed, Reads_cache passed
            Breaker: survived (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            Victim: survived (cold run), to be read again alone
            """);
    }

    [Test]
    public async Task Nor_does_a_cache_an_earlier_one_filled_let_the_next_one_left_survive()
    {
        var s = new SweepScenario();
        var filler = s.Mutant("Filler");
        var hidden = s.Mutant("Hidden");
        s.Test("Matches_snapshot", ms: 1).Covers(filler, hidden)
            .FailsOnSnapshot("Out.received.txt", when: run => !run.Unmutated && run.Attempt == 1);
        s.Test("Reads_cache", ms: 2).Covers(filler, hidden)
            .MissesTheMutant(when: run => run.Is(hidden) && run.After(filler))
            .Fails(when: run => run.Is(hidden));

        await s.ReadsToTheEnd("""
            worker 1: Filler → Matches_snapshot failed on Out.received.txt
            worker 1: no mutant → Matches_snapshot passed
            worker 1: Hidden → Matches_snapshot failed on Out.received.txt
            worker 1: no mutant → Matches_snapshot passed
            worker 2: Filler → Matches_snapshot passed
            worker 2: Hidden → Matches_snapshot passed
            worker 3: Filler → Matches_snapshot passed, Reads_cache passed
            worker 3: Hidden → Matches_snapshot passed, Reads_cache passed without running the mutant's code
            worker 4: Hidden → Matches_snapshot passed, Reads_cache failed
            worker 4: no mutant → Reads_cache passed
            Filler: survived (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            Hidden: killed by Reads_cache (fresh worker, a survivor whose own code didn't run in its warm run read a second time), to be read again alone
            """);
    }

    [Test]
    public async Task A_survivor_that_only_fails_after_another_in_the_same_worker_survives()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        var breaker = s.Mutant("Breaker");
        var victim = s.Mutant("Victim");
        s.Test("Matches_snapshot").Covers(guard, breaker, victim)
            .FailsOnSnapshot("Out.received.txt",
                when: run => run.Is(guard) || (run.Is(breaker) && run.Attempt == 2)
                    || (run.After(breaker) && !run.After(guard)));

        await s.ReadsToTheEnd("""
            worker 1: Guard → Matches_snapshot failed on Out.received.txt
            worker 1: no mutant → Matches_snapshot passed
            worker 1: Breaker → Matches_snapshot passed
            worker 1: Victim → Matches_snapshot passed
            worker 2: Guard → Matches_snapshot failed on Out.received.txt
            worker 3: no mutant → Matches_snapshot passed
            worker 4: no mutant → Matches_snapshot passed
            worker 5: Breaker → Matches_snapshot failed on Out.received.txt
            worker 5: Victim → Matches_snapshot failed on Out.received.txt
            worker 5: no mutant → Matches_snapshot failed on Out.received.txt
            worker 6: Victim → Matches_snapshot passed
            Guard: killed by Matches_snapshot (warm lane), to be read again alone
            Breaker: killed by Matches_snapshot (cold run, run again alone after passing a test that writes a snapshot file)
            Victim: survived (warm lane)
            """);
    }

    [Test]
    public async Task A_survivor_whose_own_earlier_test_breaks_a_later_one_is_killed_after_another_too()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        var other = s.Mutant("Other");
        var filler = s.Mutant("Filler");
        var victim = s.Mutant("Victim");

        bool Filled(Situation run) => run.Earlier.Contains((victim, "Fills")) && !run.After(guard);

        s.Test("Fills", ms: 1).Covers(guard, filler, victim)
            .FailsOnSnapshot("Out.received.txt", when: run => run.Is(guard));
        s.Test("Reads", ms: 2).Covers(other, filler, victim)
            .FailsOnSnapshot("Out.received.txt", when: run => run.Is(other) || Filled(run));

        await s.ReadsToTheEnd("""
            worker 1: Guard → Fills failed on Out.received.txt
            worker 1: no mutant → Fills passed
            worker 1: Other → Reads failed on Out.received.txt
            worker 1: no mutant → Reads passed
            worker 1: Filler → Fills passed, Reads passed
            worker 1: Victim → Fills passed, Reads passed
            worker 2: Guard → Fills failed on Out.received.txt
            worker 2: Other → Reads failed on Out.received.txt
            worker 2: no mutant → Reads passed
            worker 3: no mutant → Fills passed
            worker 4: no mutant → Reads passed
            worker 5: no mutant → Fills passed, Reads passed
            worker 6: Filler → Fills passed
            worker 6: Filler → Reads passed
            worker 6: Victim → Fills passed
            worker 6: Victim → Reads failed on Out.received.txt
            worker 6: no mutant → Reads failed on Out.received.txt
            worker 7: Victim → Fills passed
            worker 7: Victim → Reads failed on Out.received.txt
            Guard: killed by Fills (warm lane), to be read again alone
            Other: killed by Reads (warm lane), to be read again alone
            Filler: survived (warm lane)
            Victim: killed by Reads (cold run, run again alone after passing a test that writes a snapshot file)
            """);
    }

    [Test]
    public async Task A_survivor_a_cache_kept_from_running_there_is_run_in_another()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        var filler = s.Mutant("Filler");
        var hidden = s.Mutant("Hidden");
        s.Test("Matches_snapshot").Covers(guard, filler, hidden)
            .MissesTheMutant(when: run => run.Is(hidden) && run.After(filler) && !run.After(guard))
            .FailsOnSnapshot("Out.received.txt", when: run => run.Is(guard) || (run.Is(hidden) && run.Attempt > 1));

        await s.ReadsToTheEnd("""
            worker 1: Guard → Matches_snapshot failed on Out.received.txt
            worker 1: no mutant → Matches_snapshot passed
            worker 1: Filler → Matches_snapshot passed
            worker 1: Hidden → Matches_snapshot passed
            worker 2: Guard → Matches_snapshot failed on Out.received.txt
            worker 3: no mutant → Matches_snapshot passed
            worker 4: no mutant → Matches_snapshot passed
            worker 5: Filler → Matches_snapshot passed
            worker 5: Hidden → Matches_snapshot passed without running the mutant's code
            worker 6: Hidden → Matches_snapshot failed on Out.received.txt
            Guard: killed by Matches_snapshot (warm lane), to be read again alone
            Filler: survived (warm lane)
            Hidden: killed by Matches_snapshot (cold run, run again alone after passing a test that writes a snapshot file)
            """);
    }

    [Test]
    public async Task One_whose_own_earlier_test_filled_the_cache_is_run_in_another_without_it()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        var other = s.Mutant("Other");
        var filler = s.Mutant("Filler");
        var hidden = s.Mutant("Hidden");
        s.Test("Fills", ms: 1).Covers(guard, filler, hidden)
            .FailsOnSnapshot("Out.received.txt", when: run => run.Is(guard));
        s.Test("Reads", ms: 2).Covers(other, filler, hidden)
            .MissesTheMutant(when: run => run.Is(hidden) && run.After("Fills") && !run.After(guard))
            .FailsOnSnapshot("Out.received.txt",
                when: run => run.Is(other) || (run.Is(hidden) && !run.After("Fills")));

        await s.ReadsToTheEnd("""
            worker 1: Guard → Fills failed on Out.received.txt
            worker 1: no mutant → Fills passed
            worker 1: Other → Reads failed on Out.received.txt
            worker 1: no mutant → Reads passed
            worker 1: Filler → Fills passed, Reads passed
            worker 1: Hidden → Fills passed, Reads passed
            worker 2: Guard → Fills failed on Out.received.txt
            worker 2: Other → Reads failed on Out.received.txt
            worker 2: no mutant → Reads passed
            worker 3: no mutant → Fills passed
            worker 4: no mutant → Reads passed
            worker 5: no mutant → Fills passed, Reads passed
            worker 6: Filler → Fills passed
            worker 6: Filler → Reads passed
            worker 6: Hidden → Fills passed
            worker 6: Hidden → Reads passed without running the mutant's code
            worker 7: Hidden → Reads failed on Out.received.txt
            Guard: killed by Fills (warm lane), to be read again alone
            Other: killed by Reads (warm lane), to be read again alone
            Filler: survived (warm lane)
            Hidden: killed by Reads (cold run, run again alone after passing a test that writes a snapshot file)
            """);
    }

    [Test]
    public async Task Only_the_first_touch_one_left_takes_a_fresh_worker()
    {
        var s = new SweepScenario();
        var table = s.Mutant("Table");
        var one = s.Mutant("One");
        var two = s.Mutant("Two");
        var three = s.Mutant("Three");
        table.FirstTouchLeftWarm = true;
        s.Test("Fills_table", ms: 1).Covers(table);
        s.Test("Shared", ms: 2).Covers(one, two, three)
            .FailsOnSnapshot("Out.received.txt", when: run => !run.Unmutated && run.Attempt == 1);

        await s.ReadsToTheEnd("""
            worker 1: Table → Fills_table passed
            worker 2: Table → Fills_table passed, Shared failed on Out.received.txt
            worker 2: no mutant → Shared passed
            worker 3: no mutant → Fills_table passed, Shared passed
            worker 2: One → Shared failed on Out.received.txt
            worker 2: no mutant → Shared passed
            worker 2: Two → Shared failed on Out.received.txt
            worker 2: no mutant → Shared passed
            worker 2: Three → Shared failed on Out.received.txt
            worker 2: no mutant → Shared passed
            worker 4: Table → Shared passed without running the mutant's code
            worker 4: One → Shared passed
            worker 4: Two → Shared passed
            worker 4: Three → Shared passed
            worker 5: Table → Fills_table passed, Shared passed without running the mutant's code
            worker 6: One → Shared passed
            worker 6: Two → Shared passed
            worker 6: Three → Shared passed
            Table: survived (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            One: survived (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            Two: survived (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            Three: survived (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            """);
    }
}

/// <summary>Kills on a port another process may have had.</summary>
public class PortKillTests
{
    [Test]
    public async Task Each_is_read_again_in_a_worker_no_other_mutant_ran_in()
    {
        var s = new SweepScenario();
        var leaker = s.Mutant("Leaker");
        var victim = s.Mutant("Victim");
        s.Test("Listens").Covers(leaker, victim)
            .FailsOnPort(when: run => run.Is(leaker) || (run.Is(victim) && (run.Attempt == 1 || run.After(leaker))));

        await s.ReadsToTheEnd("""
            worker 1: Leaker → Listens failed on a port in use
            worker 1: no mutant → Listens passed
            worker 1: Victim → Listens failed on a port in use
            worker 1: no mutant → Listens passed
            worker 2, started with Leaker: Leaker → Listens failed on a port in use
            worker 3, started with Victim: Victim → Listens passed
            worker 4: Victim → Listens passed
            Leaker: killed by Listens (warm lane), to be read again alone
            Victim: survived (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            """);
    }

    [Test]
    public async Task A_worker_that_crashed_over_one_is_read_again_too()
    {
        var s = new SweepScenario();
        var leaker = s.Mutant("Leaker");
        var next = s.Mutant("Next");
        s.Test("Serves").Covers(leaker, next)
            .CrashesOnPort(when: run => run.Attempt == 1 || run.After(leaker));

        await s.ReadsToTheEnd("""
            worker 1: Leaker → Serves crashed the worker (134)
            worker 2: Next → Serves crashed the worker (134)
            worker 3: Leaker → Serves passed
            worker 4: Next → Serves passed
            Leaker: survived (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            Next: survived (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            """);
    }

    [Test]
    public async Task A_mutant_that_crashes_it_alone_as_well_stays_killed()
    {
        var s = new SweepScenario();
        var leaker = s.Mutant("Leaker");
        s.Test("Serves").Covers(leaker).CrashesOnPort(when: run => run.Is(leaker));

        await s.ReadsToTheEnd("""
            worker 1: Leaker → Serves crashed the worker (134)
            worker 2: Leaker → Serves crashed the worker (134)
            Leaker: killed, hard-killed past its budget (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            """);
    }

    [Test]
    public async Task A_first_touch_kill_on_one_is_read_again_with_its_files_tests()
    {
        var s = new SweepScenario();
        var table = s.Mutant("Table");
        var other = s.Mutant("Other");
        table.FirstTouchLeftWarm = true;
        s.Test("Fills_table", ms: 1).Covers(table);
        s.Test("Shared", ms: 2).Covers(other)
            .FailsOnPort(when: run => run.Is(table) && run.Attempt == 1);
        s.Test("Reads_table", ms: 3).Covers(other).Fails(when: run => run.Is(table));

        await s.ReadsToTheEnd("""
            worker 1: Table → Fills_table passed
            worker 2: Table → Fills_table passed, Shared failed on a port in use
            worker 2: no mutant → Shared passed
            worker 3: no mutant → Fills_table passed, Shared passed, Reads_table passed
            worker 2: Other → Shared passed, Reads_table passed
            worker 4, started with Table: Table → Shared passed without running the mutant's code
            worker 5: Table → Fills_table passed, Shared passed without running the mutant's code, Reads_table failed
            Table: killed by Reads_table (warm lane, re-decided alone after failing on something test processes share), to be read again alone
            Other: survived (warm lane)
            """);
    }
}
