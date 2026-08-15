namespace Mutato.Cli;

/// <summary>
/// The warm phase's per-mutant budget arithmetic, sized from the coverage pass's baseline
/// timings. TIGHT by design: a mutant's covering tests take ~their baseline time unless the
/// mutant hangs, so budget = 4× that baseline (headroom for a legitimately-slower mutated
/// path) floored at 1.5s and ceilinged at --timeout (default 10s). Hangs are then killed in
/// ~1.5–10s instead of a flat 10s everywhere. Pure arithmetic over the baseline dictionaries —
/// <see cref="WarmSweep"/> holds one instance and asks per mutant.
/// </summary>
internal sealed class SweepBudget
{
    private const double BaselineHeadroom = 4.0;
    private const int MutantBudgetFloorMs = 1500;
    // Per-covering-test budget bounds (each test travels with its own budget).
    private const int TestBudgetFloorMs = 1000;
    private const int PipelineSlackMs = 500;
    // Envelope ceiling = k× the largest magnitude any covering test legitimately reported;
    // floored so small-magnitude tests still get headroom, unbounded above (a legit large
    // magnitude must not be false-killed).
    private const double EnvelopeHeadroom = 8.0;
    private const int EnvelopeFloor = 50;

    private readonly IReadOnlyDictionary<string, double> caseMs;
    private readonly IReadOnlyDictionary<string, double> caseEnvelope;
    private readonly int ceilingMs;

    /// <param name="caseMs">Per-case baseline durations (ms), from the coverage pass's .time
    /// sidecar.</param>
    /// <param name="caseEnvelope">Per-test max magnitudes from the cooperative budget guard
    /// (.budget sidecar) — empty when no adapter is installed.</param>
    /// <param name="timeoutSec">--timeout: the per-mutant budget ceiling, in seconds.</param>
    public SweepBudget(IReadOnlyDictionary<string, double> caseMs,
        IReadOnlyDictionary<string, double> caseEnvelope, int timeoutSec)
    {
        this.caseMs = caseMs;
        this.caseEnvelope = caseEnvelope;
        ceilingMs = timeoutSec * 1000;
    }

    /// <summary>What the coverage pass says this mutant's covering tests cost: their summed
    /// baseline, un-scaled — the term that was always inside <see cref="AdaptiveMs"/>, named.
    /// An unmeasured test contributes 0, which is what the budget arithmetic wants (it floors)
    /// but NOT what the drift watch wants — see <see cref="TryPredictedMs"/>.</summary>
    public double PredictedMs(IReadOnlyList<string> coveringTests) =>
        coveringTests.Sum(u => caseMs.GetValueOrDefault(u));

    /// <summary>The same sum, but reporting whether the coverage pass actually MEASURED this
    /// mutant's covering set — the distinction the drift watch needs and the budgets do not.
    /// Baselines are serialised to one decimal place, so a test faster than 0.05ms legitimately
    /// reads back as <c>0.0</c>: a real measurement of zero, which the drift score handles (it
    /// is where an instant-test target gets its pure-excess sensitivity). Absent is the other
    /// thing entirely — a sum over an incomplete set under-predicts, and reading "unknown" as
    /// "slow" would recycle a healthy worker. False therefore when the covering set is empty or
    /// ANY covering test carries no baseline; the out value is the partial sum, unused.</summary>
    public bool TryPredictedMs(IReadOnlyList<string> coveringTests, out double predictedMs)
    {
        predictedMs = 0;
        foreach (var u in coveringTests)
        {
            if (!caseMs.TryGetValue(u, out var ms))
            {
                return false;
            }

            predictedMs += ms;
        }

        return coveringTests.Count > 0;
    }

    /// <summary>The mutant's total budget: headroom × the summed baseline of its covering
    /// tests, floored and ceilinged.</summary>
    public int AdaptiveMs(IReadOnlyList<string> coveringTests) =>
        (int)Math.Clamp(BaselineHeadroom * PredictedMs(coveringTests), MutantBudgetFloorMs, ceilingMs);

    /// <summary>Inactivity window for PRG-capable workers: a hang is SILENCE (no test
    /// completing), so it only needs to cover the single slowest covering test's mutated
    /// runtime (same headroom) — independent of how many tests cover the mutant. This is what
    /// lets a 200-covering-test mutant keep a 10s total budget while a hang inside it is
    /// still killed in ~2s.</summary>
    public int InactivityMs(IReadOnlyList<string> coveringTests)
    {
        double max = coveringTests.Select(u => caseMs.GetValueOrDefault(u)).DefaultIfEmpty(0).Max();
        return (int)Math.Clamp(BaselineHeadroom * max + PipelineSlackMs, MutantBudgetFloorMs, ceilingMs);
    }

    /// <summary>Per-mutant budget ceiling from the cooperative envelope guard. 0 when no
    /// covering test reported a baseline magnitude (no adapter installed) — the worker then
    /// leaves the budget guard off.</summary>
    public int EnvelopeCeiling(IReadOnlyList<string> coveringTests)
    {
        double max = coveringTests.Select(u => caseEnvelope.GetValueOrDefault(u)).DefaultIfEmpty(0).Max();
        return max <= 0 ? 0 : (int)Math.Max(EnvelopeFloor, EnvelopeHeadroom * max);
    }

    /// <summary>Each covering test travels with its OWN budget (headroom × its baseline +
    /// pipeline slack, capped at the mutant's total budget): the worker's watchdog kills the
    /// run as soon as the CURRENT test overstays, so a hang inside a fast test dies in ~1s
    /// even when the mutant is also covered by legitimately slow tests (which get their own
    /// big budgets).</summary>
    public (string Uid, int BudgetMs)[] PerTestBudgets(IReadOnlyList<string> coveringTests, int mutantBudgetMs) =>
        coveringTests.Select(u =>
            (Uid: u, BudgetMs: (int)Math.Clamp(BaselineHeadroom * caseMs.GetValueOrDefault(u) + PipelineSlackMs, TestBudgetFloorMs, mutantBudgetMs))).ToArray();
}
