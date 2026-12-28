namespace Cli.Tests;

/// <summary>What routing and the history make of a mutant before it is read (<see cref="SweepPriors"/>).</summary>
public class SweepPriorsTests
{
    private static readonly IReadOnlySet<int> None = new HashSet<int>();
    private static readonly Dictionary<int, string[]> NoneOffFlow = [];

    [Test]
    public async Task A_mutant_whose_kill_would_be_read_again_wants_a_worker_nothing_ran_in()
    {
        const int plain = 1, warmFirst = 2, typeInit = 3, offFlow = 4, offFlowSeenBefore = 5, survivedLastRun = 6;
        var priors = new SweepPriors
        {
            WarmFirst = new HashSet<int> { warmFirst, typeInit },
            TypeInitFirst = new HashSet<int> { typeInit },
            OffFlow = new Dictionary<int, string[]> { [offFlow] = ["T"], [offFlowSeenBefore] = ["T"] },
            KillsSeenBefore = new HashSet<int> { offFlowSeenBefore },
            SurvivedLastRun = new HashSet<int> { survivedLastRun },
        };

        int[] Wanting(bool cleanReplayOn) =>
            [.. Enumerable.Range(plain, survivedLastRun).Where(m => priors.WantsFreshWorker(m, cleanReplayOn))];

        await Assert.That(Wanting(cleanReplayOn: true)).IsEquivalentTo([offFlow, survivedLastRun]);
        // With no clean replay to vouch for it, a warm-first kill is read again as well.
        await Assert.That(Wanting(cleanReplayOn: false)).IsEquivalentTo([warmFirst, offFlow, survivedLastRun]);
    }

    [Test]
    public async Task A_type_initializer_mutant_the_second_pass_finds_first_touch_is_read_as_one()
    {
        var priors = new SweepPriors { WarmFirst = new HashSet<int> { 1 }, TypeInitFirst = new HashSet<int> { 1 } };

        await Assert.That(priors.Of(1, None, NoneOffFlow)).IsEqualTo(
            new MutantPriors(WarmFirst: true, TypeInitFirst: true));
        await Assert.That(priors.Of(1, new HashSet<int> { 1 }, NoneOffFlow)).IsEqualTo(
            new MutantPriors(FirstTouchLeftWarm: true));
        string[] offFlowTests = ["T"];
        await Assert.That(priors.Of(1, new HashSet<int> { 1 }, new Dictionary<int, string[]> { [1] = offFlowTests }))
            .IsEqualTo(new MutantPriors(FirstTouchLeftWarm: true, RereadKill: true, OffFlowTests: offFlowTests));
    }
}
