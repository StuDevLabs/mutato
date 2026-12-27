namespace Cli.Tests.Scenarios;

/// <summary>When a lane gives up its worker, and what the mutants around that get.</summary>
public class WorkerHealthTests
{
    [Test]
    public async Task A_worker_where_mutant_after_mutant_times_out_is_replaced_and_each_is_read_again()
    {
        var s = new SweepScenario();
        var mutants = Enumerable.Range(1, DriftDetector.BurstK).Select(i => s.Mutant($"M{i}")).ToArray();
        s.Test("Is_squeezed").Covers(mutants).TimesOut(when: run => run.Attempt == 1);

        await s.Reads("""
            worker 1: M1 → Is_squeezed timed out
            worker 1: M2 → Is_squeezed timed out
            worker 1: M3 → Is_squeezed timed out
            worker 2: M1 → Is_squeezed passed
            worker 2: M2 → Is_squeezed passed
            worker 2: M3 → Is_squeezed passed
            M1: survived (warm lane, re-scored after a cooperative timeout)
            M2: survived (warm lane, re-scored after a cooperative timeout)
            M3: survived (warm lane, re-scored after a cooperative timeout)
            """);
    }

    [Test]
    public async Task A_worker_that_holds_more_than_a_lanes_share_of_the_memory_is_replaced_between_mutants()
    {
        var s = new SweepScenario { LaneMb = 500 };
        var hungry = s.Mutant("Hungry");
        var next = s.Mutant("Next");
        s.Test("Leaks").Covers(hungry).LeavesMb = 1000;
        s.Test("Passes").Covers(next);

        await s.Reads("""
            worker 1: Hungry → Leaks passed
            worker 2: Next → Passes passed
            Hungry: survived (warm lane)
            Next: survived (warm lane)
            """);
    }

    [Test]
    public async Task When_no_worker_starts_to_go_on_in_what_is_left_stays_unscored()
    {
        var s = new SweepScenario();
        s.Suite.WorkersThatStart = 1;
        var stuck = s.Mutant("Stuck");
        var next = s.Mutant("Next");
        s.Test("Waits").Covers(stuck, next).Hangs(when: run => run.Is(stuck));

        // One more lane is tried for what the first left.
        await s.Reads("""
            worker 1: Stuck → Waits hung
            no worker started
            no worker started
            Stuck: killed, hard-killed past its budget (warm lane)
            Next: unscored
            """);
    }

    [Test]
    public async Task When_no_worker_starts_to_check_a_kill_in_the_mutant_stays_unscored()
    {
        var s = new SweepScenario();
        s.Suite.WorkersThatStart = 1;
        var breaker = s.Mutant("Breaker");
        var victim = s.Mutant("Victim");
        s.Test("Fills_cache").Covers(breaker);
        s.Test("Reads_cache").Covers(victim).Fails(when: run => run.After(breaker));

        await s.Reads("""
            worker 1: Breaker → Fills_cache passed
            worker 1: Victim → Reads_cache failed
            worker 1: no mutant → Reads_cache failed
            no worker started
            Breaker: survived (warm lane)
            Victim: unscored
            """);
    }

    [Test]
    [Arguments(LateCrash.BeforeNextRun, "the worker was gone")]
    [Arguments(LateCrash.AsNextRunStarts, "the worker crashed before any test started")]
    public async Task A_worker_that_dies_after_a_mutants_run_decides_nothing_about_the_next(LateCrash crash, string how)
    {
        var s = new SweepScenario();
        var breaker = s.Mutant("Breaker");
        var next = s.Mutant("Next");
        s.Test("Leaves_a_thread").Covers(breaker).CrashesItsWorkerLater(when: run => run.Is(breaker), crash);
        s.Test("Passes").Covers(next);

        await s.Reads($"""
            worker 1: Breaker → Leaves_a_thread passed
            worker 1: Next → {how}
            worker 2: Next → Passes passed
            Breaker: survived (warm lane)
            Next: survived (fresh worker, read again after its worker died before any of its tests ran)
            """);
    }

    [Test]
    public async Task A_mutant_that_crashes_the_suites_set_up_in_a_fresh_worker_too_is_killed()
    {
        var s = new SweepScenario();
        var first = s.Mutant("First");
        var breaker = s.Mutant("Breaker");
        s.Suite.SetUpCrashes = m => m == breaker;
        s.Test("Passes").Covers(first, breaker);

        await s.Reads("""
            worker 1: First → Passes passed
            worker 1: Breaker → the worker crashed before any test started
            worker 2: Breaker → the worker crashed before any test started
            First: survived (warm lane)
            Breaker: killed, hard-killed past its budget (fresh worker, read again after its worker died before any of its tests ran)
            """);
    }

    [Test]
    public async Task The_first_mutant_of_a_worker_that_crashes_the_suites_set_up_is_killed_at_once()
    {
        var s = new SweepScenario();
        var breaker = s.Mutant("Breaker");
        s.Suite.SetUpCrashes = m => m == breaker;
        s.Test("Passes").Covers(breaker);

        await s.Reads("""
            worker 1: Breaker → the worker crashed before any test started
            Breaker: killed, hard-killed past its budget (warm lane)
            """);
    }

    [Test]
    public async Task When_workers_die_before_they_run_anything_the_mutant_stays_unscored()
    {
        var s = new SweepScenario();
        s.Suite.DiesOnceReady = _ => true;
        var guard = s.Mutant("Guard");
        s.Test("Rejects_null").Covers(guard);

        await s.Reads("""
            worker 1: Guard → the worker was gone
            worker 2: Guard → the worker was gone
            Guard: unscored
            """);
    }
}
