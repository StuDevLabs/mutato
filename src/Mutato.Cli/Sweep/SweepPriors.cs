using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Sweep;

/// <summary>
/// What is known of a sweep's mutants before any is read: how the coverage pass routed them, and what the run history
/// saw of them. <see cref="Of"/> gives one mutant's, which its rechecks are planned from (<see cref="RecheckPlan"/>).
/// Sets hold mutant ids; one left out is empty.
/// </summary>
internal sealed record SweepPriors
{
    private static readonly IReadOnlySet<int> NoIds = new HashSet<int>();
    private static readonly IReadOnlyDictionary<int, string[]> NoTests = new Dictionary<int, string[]>();

    // After the empty sets it is made of.
    public static readonly SweepPriors None = new();

    /// <summary>Also hit outside any test: read with their named tests first, and a survivor goes on to a cold run.
    /// Holds <see cref="TypeInitFirst"/> too.</summary>
    public IReadOnlySet<int> WarmFirst
    {
        get; init;
    } = NoIds;

    /// <summary>Warm-first for a hit under a type initializer alone. Only their survivors owe the cold run: a kill is
    /// the mutant's own code failing a test in it, as any warm kill is, so it isn't read twice.</summary>
    public IReadOnlySet<int> TypeInitFirst
    {
        get; init;
    } = NoIds;

    /// <summary>Hit off their test's flow and attributed to the running test, each with the tests that reached it only
    /// that way: a kill by one of those, or by no named test, repeats in a fresh worker.</summary>
    public IReadOnlyDictionary<int, string[]> OffFlow
    {
        get; init;
    } = NoTests;

    /// <summary>The tests that killed a mutant before, which it runs first.</summary>
    public IReadOnlyDictionary<int, string[]> KnownKillers
    {
        get; init;
    } = NoTests;

    /// <summary>Last run saw them killed by a <see cref="KnownKillers"/> test under the same code, tests and engine: the
    /// same kill again needs no second look.</summary>
    public IReadOnlySet<int> KillsSeenBefore
    {
        get; init;
    } = NoIds;

    /// <summary>Last run saw them survive: a kill is read again in a fresh worker.</summary>
    public IReadOnlySet<int> SurvivedLastRun
    {
        get; init;
    } = NoIds;

    /// <summary>Last run saw them killed under the same code and tests: a survivor is read again in a fresh worker,
    /// where no earlier mutant has filled a cache the mutant would build.</summary>
    public IReadOnlySet<int> KilledLastRun
    {
        get; init;
    } = NoIds;

    /// <summary>Survivors of an earlier run some of whose tests are new or changed, with those tests: they run no
    /// others while those decide them.</summary>
    public IReadOnlyDictionary<int, string[]> Narrowed
    {
        get; init;
    } = NoTests;

    /// <summary>Mutants a second unmutated pass still under way may route another way. They wait for it: read before,
    /// their verdict would depend on how fast the pass was.</summary>
    public IReadOnlySet<int> AwaitSecondPass
    {
        get; init;
    } = NoIds;

    /// <summary>Whether its routing can have a kill of <paramref name="mutant"/> read twice.</summary>
    public bool KillReadTwice(int mutant) =>
        (WarmFirst.Contains(mutant) || OffFlow.ContainsKey(mutant)) && !TypeInitFirst.Contains(mutant);

    /// <summary>Whether <paramref name="mutant"/>'s kill could be read again in a fresh worker unless its first reading
    /// is in one: such a mutant is given to a worker nothing has run in, where there is one.</summary>
    /// <param name="cleanReplayOn">A warm-first kill is vouched for by its clean replay instead.</param>
    public bool WantsFreshWorker(int mutant, bool cleanReplayOn) =>
        ((!cleanReplayOn && WarmFirst.Contains(mutant) && !TypeInitFirst.Contains(mutant)) || OffFlow.ContainsKey(
            mutant))
            && !TrustsKill(mutant)
        || SurvivedLastRun.Contains(mutant);

    /// <param name="firstTouchLeftWarm">The first-touch mutants the scan left warm over its cold budget, which a second
    /// pass that lands mid-sweep adds to.</param>
    /// <param name="offFlowHit">The mutants the coverage pass saw hit off their test's flow, however routed, as
    /// <see cref="OffFlow"/>.</param>
    public MutantPriors Of(int mutant, IReadOnlySet<int> firstTouchLeftWarm,
        IReadOnlyDictionary<int, string[]> offFlowHit)
    {
        var priors = new MutantPriors(WarmFirst.Contains(mutant), OffFlow.ContainsKey(mutant), TypeInitFirst.Contains(
            mutant),
            TrustsKill(mutant), KnownKillers.GetValueOrDefault(mutant), SurvivedLastRun.Contains(mutant),
            KilledLastRun.Contains(mutant), firstTouchLeftWarm.Contains(mutant), KillsSeenBefore.Contains(mutant),
            OffFlow.GetValueOrDefault(mutant));
        // Warm-first for a type initializer when it was routed, and first-touch once the second pass landed: the
        // first-touch read decides it.
        return priors is { TypeInitFirst: true, FirstTouchLeftWarm: true }
            ? priors with
            {
                WarmFirst = false,
                TypeInitFirst = false,
                RereadKill = offFlowHit.ContainsKey(mutant),
                OffFlowTests = offFlowHit.GetValueOrDefault(mutant)
            }
            : priors;
    }

    private bool TrustsKill(int mutant) => KillsSeenBefore.Contains(mutant) && KillReadTwice(mutant);
}
