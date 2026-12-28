namespace Cli.Tests.Scenarios;

/// <summary>
/// When a failing test is not enough for a kill. A warm worker has run other mutants before this one, so a failure there
/// may be what one of them left behind; each scenario is one way of telling the two apart.
/// </summary>
public class KillTrustTests
{
    [Test]
    public async Task A_test_an_earlier_mutant_broke_does_not_kill_and_the_whole_suite_decides()
    {
        var s = new SweepScenario();
        var breaker = s.Mutant("Breaker");
        var victim = s.Mutant("Victim");
        s.Test("Fills_cache").Covers(breaker);
        s.Test("Reads_cache").Covers(victim).Fails(when: run => run.After(breaker));

        await s.Reads("""
            worker 1: Breaker → Fills_cache passed
            worker 1: Victim → Reads_cache failed
            worker 1: no mutant → Reads_cache failed
            worker 2: Victim → Reads_cache passed
            Breaker: survived (warm lane)
            Victim: left to a cold run (CleanReplay)
            """);
    }

    [Test]
    public async Task A_mutant_that_fails_its_test_in_a_fresh_worker_too_is_killed_whatever_was_left_in_the_first()
    {
        var s = new SweepScenario();
        var breaker = s.Mutant("Breaker");
        var victim = s.Mutant("Victim");
        s.Test("Fills_cache").Covers(breaker);
        s.Test("Reads_cache").Covers(victim).Fails(when: run => run.After(breaker) || run.Is(victim));

        await s.Reads("""
            worker 1: Breaker → Fills_cache passed
            worker 1: Victim → Reads_cache failed
            worker 1: no mutant → Reads_cache failed
            worker 2: Victim → Reads_cache failed
            worker 2: no mutant → Reads_cache passed
            Breaker: survived (warm lane)
            Victim: killed by Reads_cache (fresh worker, re-decided after its failing test failed again with no mutant active)
            """);
    }

    [Test]
    public async Task A_mutant_that_breaks_its_own_worker_is_killed_and_the_next_mutant_gets_another()
    {
        var s = new SweepScenario();
        var breaker = s.Mutant("Breaker");
        var next = s.Mutant("Next");
        s.Test("Reads_cache").Covers(breaker, next).Fails(when: run => run.Is(breaker) || run.After(breaker));

        // The new worker first runs the test twice with no mutant, to learn whether its replay can be believed.
        await s.Reads("""
            worker 1: Breaker → Reads_cache failed
            worker 1: no mutant → Reads_cache failed
            worker 2: no mutant → Reads_cache passed
            worker 2: no mutant → Reads_cache passed
            worker 2: Next → Reads_cache passed
            Breaker: killed by Reads_cache (warm lane)
            Next: survived (warm lane)
            """);
    }

    [Test]
    public async Task One_that_breaks_the_fresh_worker_it_was_moved_to_is_killed_and_the_next_mutant_gets_another()
    {
        var s = new SweepScenario();
        var breaker = s.Mutant("Breaker");
        var alsoBreaks = s.Mutant("Also_breaks");
        var next = s.Mutant("Next");
        s.Test("Fills_cache").Covers(breaker);
        s.Test("Reads_cache").Covers(alsoBreaks, next)
            .Fails(when: run => run.Is(alsoBreaks) || run.After(breaker) || run.After(alsoBreaks));

        await s.Reads("""
            worker 1: Breaker → Fills_cache passed
            worker 1: Also_breaks → Reads_cache failed
            worker 1: no mutant → Reads_cache failed
            worker 2: Also_breaks → Reads_cache failed
            worker 2: no mutant → Reads_cache failed
            worker 3: no mutant → Reads_cache passed
            worker 3: no mutant → Reads_cache passed
            worker 3: Next → Reads_cache passed
            Breaker: survived (warm lane)
            Also_breaks: killed by Reads_cache (fresh worker, re-decided after its failing test failed again with no mutant active)
            Next: survived (warm lane)
            """);
    }

    [Test]
    public async Task A_test_that_never_passes_alone_is_not_replayed_again()
    {
        var s = new SweepScenario();
        var first = s.Mutant("First");
        var second = s.Mutant("Second");
        s.Test("Sets_up", ms: 1).Covers(first, second);
        s.Test("Needs_set_up").Covers(first, second).Fails(when: run => run.Alone || !run.Unmutated);

        await s.Reads("""
            worker 1: First → Sets_up passed, Needs_set_up failed
            worker 1: no mutant → Needs_set_up failed
            worker 2: no mutant → Needs_set_up failed
            worker 3: Second → Sets_up passed, Needs_set_up failed
            First: killed by Needs_set_up (warm lane)
            Second: killed by Needs_set_up (warm lane)
            """);
    }

    [Test]
    public async Task A_failure_cached_under_an_earlier_mutant_is_read_again_in_a_fresh_worker()
    {
        var s = new SweepScenario();
        var thrower = s.Mutant("Thrower");
        var victim = s.Mutant("Victim");
        s.Test("Swallows_error").Covers(thrower);
        s.Test("Uses_type").Covers(victim).FailsOnFailureCachedBy(thrower, when: run => run.After(thrower));

        await s.Reads("""
            worker 1: Thrower → Swallows_error passed
            worker 1: Victim → Uses_type failed on a failure cached under Thrower
            worker 2: Victim → Uses_type passed
            Thrower: survived (warm lane)
            Victim: survived (fresh worker, re-decided after a failure carried over from an earlier run of mutant #1)
            """);
    }

    [Test]
    public async Task A_kill_whose_worker_left_with_it_is_read_again_where_its_test_can_be_replayed()
    {
        var s = new SweepScenario();
        var before = s.Mutant("Before");
        var guard = s.Mutant("Guard");
        s.Test("Passes").Covers(before);
        s.Test("Rejects_null").Covers(guard)
            .FailsAndItsWorkerLeaves(when: run => run.Is(guard) && run.Attempt == 1)
            .Fails(when: run => run.Is(guard));

        await s.Reads("""
            worker 1: Before → Passes passed
            worker 1: Guard → Rejects_null failed, and the worker left
            worker 2: Guard → Rejects_null failed
            worker 2: no mutant → Rejects_null passed
            Before: survived (warm lane)
            Guard: killed by Rejects_null (fresh worker, re-decided after a sibling test overstayed following a failure)
            """);
    }

    [Test]
    public async Task A_kill_whose_fresh_worker_left_with_it_stands_and_the_next_mutant_gets_another()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        var next = s.Mutant("Next");
        s.Test("Rejects_null").Covers(guard, next).FailsAndItsWorkerLeaves(when: run => run.Is(guard));

        await s.Reads("""
            worker 1: Guard → Rejects_null failed, and the worker left
            worker 2: Next → Rejects_null passed
            Guard: killed by Rejects_null (warm lane)
            Next: survived (warm lane)
            """);
    }

    [Test]
    public async Task A_kill_on_a_snapshot_file_is_marked_to_be_read_again_once_nothing_else_runs()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        s.Test("Matches_snapshot").Covers(guard).FailsOnSnapshot("Out.received.txt", when: run => run.Is(guard));

        await s.Reads("""
            worker 1: Guard → Matches_snapshot failed on Out.received.txt
            worker 1: no mutant → Matches_snapshot passed
            Guard: killed by Matches_snapshot (warm lane), to be read again alone
            """);
    }
}

/// <summary>Mutants whose routing or history says one kill isn't enough.</summary>
public class KillReadTwiceTests
{
    [Test]
    public async Task A_mutant_that_also_ran_outside_any_test_must_fail_its_test_twice()
    {
        var s = new SweepScenario();
        var before = s.Mutant("Before");
        var global = s.Mutant("Global");
        global.WarmFirst = true;
        s.Test("Passes").Covers(before);
        s.Test("Reads_global").Covers(global).Fails(when: run => run.Is(global));

        await s.Reads("""
            worker 1: Before → Passes passed
            worker 1: Global → Reads_global failed
            worker 1: no mutant → Reads_global passed
            worker 1: Global → Reads_global failed
            worker 1: no mutant → Reads_global passed
            Before: survived (warm lane)
            Global: killed by Reads_global (warm lane)
            """);
    }

    [Test]
    public async Task If_it_fails_once_only_a_fresh_worker_reads_it_and_a_survivor_there_owes_a_cold_run()
    {
        var s = new SweepScenario();
        var before = s.Mutant("Before");
        var global = s.Mutant("Global");
        global.WarmFirst = true;
        s.Test("Passes").Covers(before);
        s.Test("Reads_global").Covers(global).Fails(when: run => run.Is(global) && run.Attempt == 1);

        await s.Reads("""
            worker 1: Before → Passes passed
            worker 1: Global → Reads_global failed
            worker 1: no mutant → Reads_global passed
            worker 1: Global → Reads_global passed
            worker 2: Global → Reads_global passed
            Before: survived (warm lane)
            Global: left to a cold run (WarmFirst)
            """);
    }

    [Test]
    public async Task A_mutant_that_ran_under_a_type_initializer_is_killed_by_one_kill_but_a_survivor_owes_a_cold_run()
    {
        var s = new SweepScenario();
        var before = s.Mutant("Before");
        var killed = s.Mutant("Killed");
        var passed = s.Mutant("Passed");
        killed.TypeInitFirst = passed.TypeInitFirst = true;
        s.Test("Passes").Covers(before);
        s.Test("Uses_type").Covers(killed, passed).Fails(when: run => run.Is(killed));

        await s.Reads("""
            worker 1: Before → Passes passed
            worker 1: Killed → Uses_type failed
            worker 1: no mutant → Uses_type passed
            worker 1: Passed → Uses_type passed
            Before: survived (warm lane)
            Killed: killed by Uses_type (warm lane)
            Passed: left to a cold run (WarmFirst)
            """);
    }

    [Test]
    public async Task A_mutant_hit_off_its_tests_flow_is_killed_only_in_a_worker_nothing_ran_in()
    {
        var s = new SweepScenario();
        var first = s.Mutant("First");
        var second = s.Mutant("Second");
        first.OffFlow = second.OffFlow = true;
        s.Test("Awaits").Covers(first, second).Fails(when: run => !run.Unmutated);

        await s.Reads("""
            worker 1: First → Awaits failed
            worker 1: no mutant → Awaits passed
            worker 1: Second → Awaits failed
            worker 2: Second → Awaits failed
            worker 2: no mutant → Awaits passed
            First: killed by Awaits (fresh worker, a kill hit off its test's flow)
            Second: killed by Awaits (fresh worker, a kill hit off its test's flow read a second time)
            """);
    }

    [Test]
    public async Task A_mutant_hit_off_one_tests_flow_is_killed_warm_by_a_test_that_reached_it_on_its_own()
    {
        var s = new SweepScenario();
        var before = s.Mutant("Before");
        var direct = s.Mutant("Direct");
        var pooled = s.Mutant("Pooled");
        direct.OffFlow = pooled.OffFlow = true;
        direct.OnFlowToo = pooled.OnFlowToo = ["Calls"];
        s.Test("Passes").Covers(before);
        s.Test("Calls").Covers(direct, pooled).Fails(when: run => run.Is(direct));
        s.Test("Sweeps").Covers(direct, pooled).Fails(when: run => run.Is(pooled));

        await s.Reads("""
            worker 1: Direct → Calls failed
            worker 1: no mutant → Calls passed
            worker 1: Before → Passes passed
            worker 1: Pooled → Calls passed, Sweeps failed
            worker 1: no mutant → Sweeps passed
            worker 2: Pooled → Sweeps failed
            worker 2: no mutant → Sweeps passed
            Before: survived (warm lane)
            Direct: killed by Calls (warm lane)
            Pooled: killed by Sweeps (fresh worker, a kill hit off its test's flow read a second time)
            """);
    }

    [Test]
    public async Task Last_runs_survivor_is_killed_only_in_a_worker_nothing_ran_in()
    {
        var s = new SweepScenario();
        var breaker = s.Mutant("Breaker");
        var victim = s.Mutant("Victim");
        breaker.SurvivedLastRun = victim.SurvivedLastRun = true;
        s.Test("Fills_cache").Covers(breaker);
        s.Test("Reads_cache").Covers(victim).Fails(when: run => run.After(breaker));

        await s.Reads("""
            worker 1: Breaker → Fills_cache passed
            worker 1: Victim → Reads_cache failed
            worker 2: Victim → Reads_cache passed
            Breaker: survived (warm lane)
            Victim: survived (fresh worker, a kill of last run's survivor read a second time)
            """);
    }

    [Test]
    public async Task A_mutant_that_wants_a_fresh_worker_goes_first_in_one()
    {
        var s = new SweepScenario();
        var plain = s.Mutant("Plain");
        var survivor = s.Mutant("Survivor");
        survivor.SurvivedLastRun = true;
        s.Test("Checks").Covers(plain, survivor).Fails(when: run => run.Is(survivor));

        await s.Reads("""
            worker 1: Survivor → Checks failed
            worker 1: no mutant → Checks passed
            worker 1: Plain → Checks passed
            Plain: survived (warm lane)
            Survivor: killed by Checks (fresh worker, a kill of last run's survivor)
            """);
    }

    [Test]
    public async Task A_failure_repeated_word_for_word_in_another_file_is_checked_once_in_a_fresh_worker()
    {
        var s = new SweepScenario { ChecksRepeatedFailures = true };
        var before = s.Mutant("Before");
        var one = s.Mutant("One", file: "One.cs");
        var two = s.Mutant("Two", file: "Two.cs");
        var three = s.Mutant("Three", file: "Three.cs");
        s.Test("Passes").Covers(before);
        s.Test("Parses").Covers(one, two, three).Fails(when: run => !run.Unmutated);

        await s.Reads("""
            worker 1: Before → Passes passed
            worker 1: One → Parses failed
            worker 1: no mutant → Parses passed
            worker 1: Two → Parses failed
            worker 1: no mutant → Parses passed
            worker 2: Two → Parses failed
            worker 2: no mutant → Parses passed
            worker 2: Three → Parses failed
            worker 2: no mutant → Parses passed
            Before: survived (warm lane)
            One: killed by Parses (warm lane)
            Two: killed by Parses (fresh worker, re-decided after failing word for word as another mutant's kill did)
            Three: killed by Parses (warm lane)
            """);
    }

    [Test]
    public async Task A_first_touch_read_that_fails_without_its_mutant_too_vouches_for_no_repeat_of_its_failure()
    {
        var s = new SweepScenario { ChecksRepeatedFailures = true };
        var table = s.Mutant("Table");
        var other = s.Mutant("Other");
        table.FirstTouchLeftWarm = true;
        var leaker = s.Mutant("Leaker", file: "Leaker.cs");
        var one = s.Mutant("One", file: "One.cs");
        var two = s.Mutant("Two", file: "Two.cs");
        s.Test("Fills_table", ms: 1).Covers(table);
        s.Test("Leaks").Covers(leaker);
        // Whichever leaves it, the leftover is gone by the time the test runs alone.
        s.Test("Reads_console", ms: 2).Covers(other, one, two)
            .Fails(when: run => (run.After("Fills_table") || run.After(leaker)) && !(run.Unmutated && run.Alone));

        await s.ReadsToTheEnd("""
            worker 1: Table → Fills_table passed
            worker 2: Table → Fills_table passed, Reads_console failed
            worker 2: no mutant → Reads_console passed
            worker 3: no mutant → Fills_table passed, Reads_console failed
            worker 4: Other → Reads_console passed
            worker 4: Leaker → Leaks passed
            worker 4: One → Reads_console failed
            worker 4: no mutant → Reads_console passed
            worker 4: Two → Reads_console failed
            worker 4: no mutant → Reads_console passed
            worker 5: Two → Reads_console passed
            worker 6: One → Reads_console passed
            Table: survived (warm lane, a first-touch survivor left warm whose file read failed with no mutant active too), to be read again next run
            Other: survived (warm lane)
            Leaker: survived (warm lane)
            One: survived (fresh worker, re-decided after failing word for word as another mutant's kill did)
            Two: survived (fresh worker, re-decided after failing word for word as another mutant's kill did)
            """);
    }
}
