namespace Cli.Tests.Scenarios;

/// <summary>A run stopped part way (Ctrl-C): what was decided stands, and what was in doubt or not reached is left
/// unscored, never killed.</summary>
public class StoppedRunTests
{
    [Test]
    public async Task What_was_decided_stands_and_the_rest_is_unscored()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        var next = s.Mutant("Next");
        s.Test("Rejects_null").Covers(guard, next).Fails(when: run => run.Is(guard));
        s.IsStoppedAfter(run => run.Is(guard));

        await s.Reads("""
            worker 1: Guard → Rejects_null failed
            worker 1: no mutant → Rejects_null passed
            Guard: killed by Rejects_null (warm lane)
            Next: unscored
            """);
    }

    [Test]
    public async Task A_worker_that_dies_as_the_run_stops_is_not_the_mutants_doing()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        s.Test("Is_interrupted").Covers(guard).Crashes(when: run => run.Is(guard));
        s.IsStoppedAfter(run => run.Is(guard));

        await s.Reads("""
            worker 1: Guard → Is_interrupted crashed the worker (134)
            Guard: unscored
            """);
    }

    [Test]
    public async Task A_kill_still_to_be_vetted_is_left_unscored()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        guard.KilledLastRunBy = "Rejects_null";
        s.Test("Rejects_null").Covers(guard).Fails(when: run => run.Unmutated || run.Attempt == 2);
        s.IsStoppedAfter(run => run.Is(guard) && run.Attempt == 2);

        await s.Reads("""
            worker 1: Guard → Rejects_null passed
            worker 2: Guard → Rejects_null failed
            worker 2: no mutant → Rejects_null failed
            Guard: unscored
            """);
    }
}
