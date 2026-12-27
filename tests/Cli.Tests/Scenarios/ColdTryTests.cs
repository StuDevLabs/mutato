using Mutato.Cli;

namespace Cli.Tests.Scenarios;

/// <summary>What is tried in a fresh worker before a mutant's cold run, which runs the whole suite: the test that
/// killed it last run, or the ones likeliest to. A kill there saves the cold run; anything else leaves it to
/// decide.</summary>
public class ColdTryTests
{
    private static readonly ColdBudget Budget = ColdBudget.For(60_000);

    [Test]
    public async Task Last_runs_killer_kills_again_alone_once_it_is_seen_to_pass_without_the_mutant()
    {
        var s = new SweepScenario();
        var setting = s.Mutant("Setting");
        var other = s.Mutant("Other");
        s.Test("Reads_setting").Covers(setting, other).Fails(when: run => run.Is(setting));

        var kill = await s.Sweep.TryKnownKillerAsync(setting.Mutant, ["Reads_setting"], null, Budget);
        var none = await s.Sweep.TryKnownKillerAsync(other.Mutant, ["Reads_setting"], null, Budget);

        await Assert.That(kill?.Uid).IsEqualTo("Reads_setting");
        await Assert.That(none).IsNull();
        await s.Says("""
            worker 1: no mutant → Reads_setting passed
            worker 2, started with Setting: Setting → Reads_setting failed
            worker 3, started with Other: Other → Reads_setting passed
            Setting: unscored
            Other: unscored
            """);
    }

    [Test]
    public async Task A_killer_that_fails_alone_whatever_the_mutant_does_is_not_tried()
    {
        var s = new SweepScenario();
        var setting = s.Mutant("Setting");
        s.Test("Needs_set_up").Covers(setting).Fails(when: run => run.Alone);

        await Assert.That(await s.Sweep.TryKnownKillerAsync(setting.Mutant, ["Needs_set_up"], null, Budget)).IsNull();
        await s.Says("""
            worker 1: no mutant → Needs_set_up failed
            Setting: unscored
            """);
    }

    [Test]
    public async Task The_types_tests_are_probed_together_and_the_one_that_fails_must_kill_alone()
    {
        var s = new SweepScenario();
        var setting = s.Mutant("Setting");
        s.Test("Quick", ms: 1);
        s.Test("Reads_setting").Fails(when: run => run.Is(setting));

        var kill = await s.Sweep.ProbeColdAsync(setting.Mutant, ["Quick", "Reads_setting"], null, Budget);

        await Assert.That(kill?.Uid).IsEqualTo("Reads_setting");
        await s.Says("""
            worker 1, started with Setting: Setting → Quick passed without running the mutant's code, Reads_setting failed
            worker 2: no mutant → Reads_setting passed
            worker 3, started with Setting: Setting → Reads_setting failed
            Setting: unscored
            """);
    }
}
