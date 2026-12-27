namespace Cli.Tests.Scenarios;

/// <summary>A survivor of an earlier run whose tests partly changed runs only the new and changed ones, for as long as
/// they decide it by themselves.</summary>
public class NarrowedSurvivorTests
{
    [Test]
    public async Task Passing_its_new_tests_it_survives_as_it_did_the_others()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        guard.OnlyNewTests = ["New"];
        s.Test("Old").Covers(guard);
        s.Test("New").Covers(guard);

        await s.Reads("""
            worker 1: Guard → New passed
            Guard: survived (warm lane)
            """);
    }

    [Test]
    public async Task A_new_test_that_passes_without_it_kills_it()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        guard.OnlyNewTests = ["New"];
        s.Test("Old").Covers(guard);
        s.Test("New").Covers(guard).Fails(when: run => run.Is(guard));

        await s.Reads("""
            worker 1: Guard → New failed
            worker 1: no mutant → New passed
            Guard: killed by New (warm lane)
            """);
    }

    [Test]
    public async Task When_its_new_tests_leave_it_in_doubt_all_of_them_run_in_a_fresh_worker()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        guard.OnlyNewTests = ["New"];
        s.Test("Old", ms: 1).Covers(guard);
        s.Test("New").Covers(guard).Fails(when: run => !run.After("Old"));

        await s.Reads("""
            worker 1: Guard → New failed
            worker 1: no mutant → New failed
            worker 2: Guard → Old passed, New passed
            Guard: survived (warm lane)
            """);
    }
}
