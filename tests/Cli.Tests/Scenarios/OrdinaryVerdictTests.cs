namespace Cli.Tests.Scenarios;

/// <summary>What one run of a mutant's covering tests decides, when nothing casts doubt on it.</summary>
public class OrdinaryVerdictTests
{
    [Test]
    public async Task A_failing_test_that_passes_without_the_mutant_kills_it()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        s.Test("Accepts_text").Covers(guard);
        s.Test("Rejects_null").Covers(guard).Fails(when: run => run.Is(guard));
        s.Test("Trims").Covers(guard);

        await s.Reads("""
            worker 1: Guard → Accepts_text passed, Rejects_null failed
            worker 1: no mutant → Rejects_null passed
            Guard: killed by Rejects_null (warm lane)
            """);
    }

    [Test]
    public async Task A_mutant_every_covering_test_passes_with_survives()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        s.Test("Accepts_text").Covers(guard);
        s.Test("Rejects_null").Covers(guard);
        s.Test("Unrelated");

        await s.Reads("""
            worker 1: Guard → Accepts_text passed, Rejects_null passed
            Guard: survived (warm lane)
            """);
    }

    [Test]
    public async Task Mutants_share_a_worker_while_nothing_goes_wrong_in_it()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        var trim = s.Mutant("Trim");
        s.Test("Rejects_null").Covers(guard).Fails(when: run => run.Is(guard));
        s.Test("Trims").Covers(trim);

        await s.Reads("""
            worker 1: Guard → Rejects_null failed
            worker 1: no mutant → Rejects_null passed
            worker 1: Trim → Trims passed
            Guard: killed by Rejects_null (warm lane)
            Trim: survived (warm lane)
            """);
    }

    [Test]
    public async Task The_fastest_test_runs_first_but_last_runs_killer_before_it()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        var trim = s.Mutant("Trim");
        trim.KilledLastRunBy = "Slow";
        s.Test("Slow", ms: 200).Covers(guard, trim).Fails(when: run => run.Is(trim));
        s.Test("Quick", ms: 1).Covers(guard, trim);

        await s.Reads("""
            worker 1: Guard → Quick passed, Slow passed
            worker 1: Trim → Slow failed
            Guard: survived (warm lane)
            Trim: killed by Slow (warm lane, the kill the run history saw last run, by the same test)
            """);
    }

    [Test]
    public async Task Covering_tests_that_go_missing_run_again_and_missing_twice_kill()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        var trim = s.Mutant("Trim");
        s.Test("Once").Covers(guard).IsMissing(when: run => run.Is(guard) && run.Attempt == 1);
        s.Test("Never").Covers(trim).IsMissing(when: run => run.Is(trim));

        await s.Reads("""
            worker 1: Guard → Once wasn't found
            worker 1: Guard → Once passed
            worker 1: Trim → Never wasn't found
            worker 1: Trim → Never wasn't found
            Guard: survived (warm lane)
            Trim: killed, covering tests under-ran (warm lane)
            """);
    }

    [Test]
    public async Task A_test_that_skips_itself_counts_as_run_only_if_it_skipped_in_the_coverage_pass_too()
    {
        var s = new SweepScenario();
        var guard = s.Mutant("Guard");
        var trim = s.Mutant("Trim");
        s.Test("Needs_windows").Covers(guard).Skips(when: _ => true).SkippedInBaseline = true;
        s.Test("Skips_under_the_mutant").Covers(trim).Skips(when: run => run.Is(trim));

        await s.Reads("""
            worker 1: Guard → Needs_windows skipped
            worker 1: Trim → Skips_under_the_mutant skipped
            worker 1: Trim → Skips_under_the_mutant skipped
            Guard: survived (warm lane)
            Trim: killed, covering tests under-ran (warm lane)
            """);
    }
}
