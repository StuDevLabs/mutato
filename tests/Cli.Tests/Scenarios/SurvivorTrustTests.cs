namespace Cli.Tests.Scenarios;

/// <summary>
/// When passing every covering test is not enough to survive: the worker may hold what the mutant's code would have
/// built, or an earlier run may have seen it killed.
/// </summary>
public class SurvivorTrustTests
{
    [Test]
    public async Task A_mutant_whose_code_a_cache_kept_from_running_is_read_again_in_a_fresh_worker()
    {
        var s = new SweepScenario();
        var filler = s.Mutant("Filler");
        var hidden = s.Mutant("Hidden");
        s.Test("Fills_cache").Covers(filler);
        s.Test("Reads_cache").Covers(hidden)
            .MissesTheMutant(when: run => run.After(filler))
            .Fails(when: run => run.Is(hidden));

        await s.Reads("""
            worker 1: Filler → Fills_cache passed
            worker 1: Hidden → Reads_cache passed without running the mutant's code
            worker 2: Hidden → Reads_cache failed
            worker 2: no mutant → Reads_cache passed
            Filler: survived (warm lane)
            Hidden: killed by Reads_cache (fresh worker, a survivor whose own code didn't run in its warm run read a second time)
            """);
    }

    [Test]
    public async Task If_its_code_does_not_run_in_a_fresh_worker_either_the_whole_suite_decides()
    {
        var s = new SweepScenario();
        var fresh = s.Mutant("Fresh");
        var used = s.Mutant("Used");
        s.Test("Never_reaches").Covers(fresh, used).MissesTheMutant(when: _ => true);

        await s.Reads("""
            worker 1: Fresh → Never_reaches passed without running the mutant's code
            worker 1: Used → Never_reaches passed without running the mutant's code
            worker 2: Used → Never_reaches passed without running the mutant's code
            Fresh: left to a cold run (UnreachedFirstFresh)
            Used: left to a cold run (UnreachedFreshNever)
            """);
    }

    [Test]
    public async Task Nor_does_it_survive_there_after_a_failure_cached_under_an_earlier_mutant()
    {
        var s = new SweepScenario();
        var first = s.Mutant("First");
        var next = s.Mutant("Next");
        s.Test("Uses_pattern").Covers(first, next)
            .FailsOnFailureCachedBy(first, when: run => run.Is(next) && run.After(first))
            .MissesTheMutant(when: run => run.Is(next));

        await s.ReadsToTheEnd("""
            worker 1: First → Uses_pattern passed
            worker 1: Next → Uses_pattern failed on a failure cached under First
            worker 2: Next → Uses_pattern passed without running the mutant's code
            cold run: Next → Uses_pattern passed without running the mutant's code
            First: survived (warm lane)
            Next: survived (cold run)
            """);
    }

    [Test]
    public async Task A_mutant_killed_last_run_survives_only_if_it_passes_in_a_fresh_worker_too()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        guard.KilledLastRunBy = "Rejects_null";
        s.Test("Rejects_null").Covers(guard);

        await s.Reads("""
            worker 1: Guard → Rejects_null passed
            worker 2: Guard → Rejects_null passed
            Guard: survived (fresh worker, a survivor of last run's kill read a second time)
            """);
    }

    [Test]
    public async Task Killed_there_by_a_test_that_passes_without_it_it_is_killed()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        guard.KilledLastRunBy = "Rejects_null";
        s.Test("Rejects_null").Covers(guard).Fails(when: run => run.Is(guard) && run.Attempt == 2);

        await s.Reads("""
            worker 1: Guard → Rejects_null passed
            worker 2: Guard → Rejects_null failed
            worker 2: no mutant → Rejects_null passed
            Guard: killed by Rejects_null (fresh worker, a survivor of last run's kill read a second time)
            """);
    }

    [Test]
    public async Task Killed_there_by_a_test_it_broke_it_is_killed_once_the_test_passes_alone_elsewhere()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        guard.KilledLastRunBy = "Rejects_null";
        s
            .Test("Rejects_null")
            .Covers(guard)
            .Fails(when: run => run.After(guard) || (run.Is(guard) && run.Attempt == 2));

        await s.Reads("""
            worker 1: Guard → Rejects_null passed
            worker 2: Guard → Rejects_null failed
            worker 2: no mutant → Rejects_null failed
            worker 3: no mutant → Rejects_null passed
            worker 3: no mutant → Rejects_null passed
            Guard: killed by Rejects_null (fresh worker, a survivor of last run's kill read a second time)
            """);
    }

    [Test]
    public async Task Killed_there_by_a_test_that_fails_alone_whatever_the_mutant_does_the_whole_suite_decides()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        guard.KilledLastRunBy = "Needs_set_up";
        s.Test("Needs_set_up").Covers(guard).Fails(when: run => run.Unmutated || run.Attempt == 2);

        await s.Reads("""
            worker 1: Guard → Needs_set_up passed
            worker 2: Guard → Needs_set_up failed
            worker 2: no mutant → Needs_set_up failed
            worker 3: no mutant → Needs_set_up failed
            Guard: left to a cold run (KillRecheck)
            """);
    }

    [Test]
    public async Task A_fresh_read_that_ends_with_no_failing_test_to_check_leaves_it_to_the_whole_suite()
    {
        var s = new SweepScenario();
        var stuck = s.Mutant("Stuck");
        var silent = s.Mutant("Silent");
        stuck.KilledLastRunBy = silent.KilledLastRunBy = "Waits";
        s.Test("Waits").Covers(stuck, silent)
            .TimesOut(when: run => run.Is(stuck) && run.Attempt == 2)
            .Hangs(when: run => run.Is(silent) && run.Attempt == 2);

        await s.Reads("""
            worker 1: Stuck → Waits passed
            worker 2: Stuck → Waits timed out
            worker 2: Silent → Waits passed
            worker 3: Silent → Waits hung
            Stuck: left to a cold run (KillRecheck)
            Silent: left to a cold run (KillRecheck)
            """);
    }
}

/// <summary>First-touch mutants: what they change is built once per process, by whichever test comes first, so their own
/// covering tests are seldom the ones that would notice. A survivor is read again with every test of its file.</summary>
public class FirstTouchTests
{
    [Test]
    public async Task A_test_of_its_file_that_notices_it_kills_it_once_the_files_tests_pass_without_it()
    {
        var s = new SweepScenario();
        var table = s.Mutant("Table");
        var other = s.Mutant("Other");
        table.FirstTouchLeftWarm = true;
        s.Test("Fills_table").Covers(table);
        s.Test("Reads_table").Covers(other).Fails(when: run => run.Is(table));

        await s.Reads("""
            worker 1: Table → Fills_table passed
            worker 2: Table → Fills_table passed, Reads_table failed
            worker 2: no mutant → Reads_table passed
            worker 3: no mutant → Fills_table passed, Reads_table passed
            worker 2: Other → Reads_table passed
            Table: killed by Reads_table (fresh worker, a first-touch survivor left warm read a second time with its file's tests)
            Other: survived (warm lane)
            """);
    }

    [Test]
    public async Task If_the_files_tests_fail_in_that_order_without_it_the_read_says_nothing_and_the_warm_pass_stands()
    {
        var s = new SweepScenario();
        var table = s.Mutant("Table");
        var other = s.Mutant("Other");
        table.FirstTouchLeftWarm = true;
        s.Test("Fills_table").Covers(table);
        s.Test("Breaks_after_it").Covers(other).Fails(when: run => !run.Alone);

        await s.Reads("""
            worker 1: Table → Fills_table passed
            worker 2: Table → Fills_table passed, Breaks_after_it failed
            worker 2: no mutant → Breaks_after_it passed
            worker 3: no mutant → Fills_table passed, Breaks_after_it failed
            worker 4: Other → Breaks_after_it passed
            Table: survived (warm lane, a first-touch survivor left warm whose file read failed with no mutant active too), to be read again next run
            Other: survived (warm lane)
            """);
    }

    [Test]
    public async Task It_survives_once_no_test_of_its_file_notices_it()
    {
        var s = new SweepScenario();
        var table = s.Mutant("Table");
        var other = s.Mutant("Other");
        table.FirstTouchLeftWarm = true;
        s.Test("Fills_table").Covers(table);
        s.Test("Reads_table").Covers(other);

        await s.Reads("""
            worker 1: Table → Fills_table passed
            worker 2: Table → Fills_table passed, Reads_table passed without running the mutant's code
            worker 2: Other → Reads_table passed
            Table: survived (fresh worker, a first-touch survivor left warm read a second time with its file's tests)
            Other: survived (warm lane)
            """);
    }

    [Test]
    public async Task One_that_failed_on_an_earlier_mutants_leftover_is_still_read_with_its_files_tests()
    {
        var s = new SweepScenario();
        var first = s.Mutant("First");
        var table = s.Mutant("Table");
        table.FirstTouchLeftWarm = true;
        s.Test("Fills_table", ms: 1).Covers(first, table)
            .FailsOnFailureCachedBy(first, when: run => run.Is(table) && run.After(first));
        s.Test("Reads_table", ms: 2).Covers(first).Fails(when: run => run.Is(table));

        await s.ReadsToTheEnd("""
            worker 1: First → Fills_table passed, Reads_table passed
            worker 1: Table → Fills_table failed on a failure cached under First
            worker 2: Table → Fills_table passed
            worker 3: Table → Fills_table passed, Reads_table failed
            worker 3: no mutant → Reads_table passed
            worker 4: no mutant → Fills_table passed, Reads_table passed
            First: survived (warm lane)
            Table: killed by Reads_table (fresh worker, a first-touch survivor left warm read a second time with its file's tests)
            """);
    }
}
