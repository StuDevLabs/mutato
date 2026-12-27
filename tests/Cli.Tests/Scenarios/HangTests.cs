namespace Cli.Tests.Scenarios;

/// <summary>
/// Mutants that never finish. A hang is a kill, but a run squeezed by a busy machine or a neighbouring mutant looks
/// the same, so a timeout gets a second reading and, beside other lanes, a reading alone once the sweep is over.
/// </summary>
public class HangTests
{
    [Test]
    public async Task A_timeout_is_read_again_behind_the_other_mutants_and_kills_the_second_time()
    {
        var s = new SweepScenario();
        var loop = s.Mutant("Loop");
        var other = s.Mutant("Other");
        s.Test("Loops").Covers(loop, other).TimesOut(when: run => run.Is(loop));

        await s.Reads("""
            worker 1: Loop → Loops timed out
            worker 1: Other → Loops passed
            worker 1: Loop → Loops timed out
            Loop: killed, cooperative timeout (warm lane, re-scored after a cooperative timeout)
            Other: survived (warm lane)
            """);
    }

    [Test]
    public async Task A_timeout_that_does_not_repeat_says_nothing_about_the_mutant()
    {
        var s = new SweepScenario();
        var slow = s.Mutant("Slow");
        s.Test("Is_squeezed").Covers(slow).TimesOut(when: run => run.Attempt == 1);

        await s.Reads("""
            worker 1: Slow → Is_squeezed timed out
            worker 1: Slow → Is_squeezed passed
            Slow: survived (warm lane, re-scored after a cooperative timeout)
            """);
    }

    [Test]
    public async Task Beside_another_lane_a_second_timeout_is_held_to_be_read_alone()
    {
        var s = new SweepScenario { Lanes = 2 };
        var loop = s.Mutant("Loop");
        s.Test("Loops").Covers(loop).TimesOut(when: run => run.Is(loop));

        await s.Reads("""
            worker 1: Loop → Loops timed out
            worker 1: Loop → Loops timed out
            Loop: held, to be read alone
            """);
    }

    [Test]
    public async Task A_worker_that_goes_silent_is_replaced_and_its_mutant_killed()
    {
        var s = new SweepScenario();
        var stuck = s.Mutant("Stuck");
        var other = s.Mutant("Other");
        s.Test("Waits").Covers(stuck, other).Hangs(when: run => run.Is(stuck));

        await s.Reads("""
            worker 1: Stuck → Waits hung
            worker 2: Other → Waits passed
            Stuck: killed, hard-killed past its budget (warm lane)
            Other: survived (warm lane)
            """);
    }

    [Test]
    public async Task Beside_another_lane_silence_an_overstay_and_a_kill_from_outside_are_held_but_a_crash_is_the_mutants_own()
    {
        var s = new SweepScenario { Lanes = 2 };
        var silent = s.Mutant("Silent");
        var overstays = s.Mutant("Overstays");
        var killed = s.Mutant("Out_of_memory");
        var crashes = s.Mutant("Overflows");
        s.Test("Runs").Covers(silent, overstays, killed, crashes)
            .Hangs(when: run => run.Is(silent))
            .Overstays(when: run => run.Is(overstays))
            .Crashes(when: run => run.Is(killed), exitCode: 137)
            .Crashes(when: run => run.Is(crashes), exitCode: 134);

        await s.Reads("""
            worker 1: Silent → Runs hung
            worker 2: Overstays → Runs overstayed
            worker 3: Out_of_memory → Runs crashed the worker (137)
            worker 4: Overflows → Runs crashed the worker (134)
            Silent: held, to be read alone
            Overstays: held, to be read alone
            Out_of_memory: held, to be read alone
            Overflows: killed, hard-killed past its budget (warm lane)
            """);
    }

    [Test]
    public async Task A_deadline_that_ends_a_wait_kills_alone_and_is_held_beside_another_lane()
    {
        foreach (var (lanes, ending) in new[]
        {
            (1, "killed by Waits (warm lane)"),
            (2, "held, to be read alone"),
        })
        {
            var s = new SweepScenario { Lanes = lanes };
            var stuck = s.Mutant("Stuck");
            s.Test("Waits").Covers(stuck).FailsAtDeadline(when: run => run.Is(stuck));

            await s.Reads($"""
                worker 1: Stuck → Waits failed at a deadline
                Stuck: {ending}
                """);
        }
    }

    [Test]
    public async Task A_run_stuck_before_its_first_test_says_nothing_about_the_mutant()
    {
        var s = new SweepScenario();
        var unlucky = s.Mutant("Unlucky");
        s.Test("Never_starts").Covers(unlucky);
        s.Suite.SetUpHangs = m => m == unlucky;

        await s.Reads("""
            worker 1: Unlucky → hung in the suite's set-up
            Unlucky: held, to be read alone
            """);
    }
}
