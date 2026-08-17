namespace Mutato.Cli;

/// <summary>
/// The warm phase's per-mutant budget arithmetic, sized from the coverage pass's baseline
/// timings. TIGHT by design: a mutant's covering tests take ~their baseline time unless the
/// mutant hangs, so budget = 4× the PREDICTION (headroom for a legitimately-slower mutated
/// path) floored at 1.5s and ceilinged at --timeout (default 10s). Hangs are then killed in
/// ~1.5–10s instead of a flat 10s everywhere. Pure arithmetic over the baseline dictionaries —
/// <see cref="WarmSweep"/> holds one instance and asks per mutant.
/// <para>
/// The prediction has TWO terms (#320/#326). Summing per-test baselines alone under-predicts a
/// wide covering set in proportion to how wide it is, because dispatching n tests costs
/// something the per-test durations never contain: on Giraffe's widest mutant, 287 covering
/// tests summed to 569ms of baselines and cost ~1394ms quiet — 825ms nowhere in the sum. That
/// turned a nominal 4× headroom into ~1.6×, decaying as the covering set grows, and the
/// engine's own 1.83× oversubscription then fabricated coop-timeouts on exactly the
/// widest-coverage mutants (the ones whose survival is most informative).
/// </para>
/// <para>
/// The term recovers a SIXTH of that gap, not all of it, and knowing which sixth matters:
/// <see cref="PerTestMs"/> is measured on the coverage pass, which is one UNFILTERED
/// whole-suite run and reads 0.44ms/test on Giraffe, while a warm rerun of a FILTERED subset
/// pays ~2.87ms/test. Enough for the budget — the widest mutant drops from 61% quiet
/// utilisation to 50%, clearing the ~55% line above which 1.83× fabricates — but NOT enough
/// for the drift detector, whose score on that same healthy mutant falls from 1.48 to only
/// ~1.23. That residual is #329.
/// </para>
/// <para>
/// The term is STATIC — derived from the coverage pass before any mutant runs, so nothing a
/// mutant does can move it. That is what keeps it on the right side of #296, which rejected
/// budgets that grow in response to observed slowness: this does not absorb a slowdown, it
/// corrects a prediction that was wrong.
/// </para>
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
    /// <param name="suiteWallMs">Measured wall time of the coverage pass — one whole suite run,
    /// unmutated. What it holds over the summed case durations is the per-test dispatch this
    /// class needs; see <see cref="PerTestMs"/>.</param>
    public SweepBudget(IReadOnlyDictionary<string, double> caseMs,
        IReadOnlyDictionary<string, double> caseEnvelope, int timeoutSec, double suiteWallMs = 0)
    {
        this.caseMs = caseMs;
        this.caseEnvelope = caseEnvelope;
        ceilingMs = timeoutSec * 1000;
        PerTestMs = caseMs.Count == 0 ? 0 : Math.Max(0, (suiteWallMs - caseMs.Values.Sum()) / caseMs.Count);
    }

    /// <summary>What one test costs to DISPATCH, over and above the time it reports as its own
    /// duration: the coverage pass's whole-suite wall, less the sum of every case it measured,
    /// spread over the cases. MEASURED rather than hardcoded because dispatch cost is a property
    /// of the HOST, not of the target — the spread is the entire reason <c>tunit-direct</c>
    /// exists (81 → 7ms per mutant), so a single constant would be several-fold wrong on at
    /// least one host.
    /// <para>
    /// Deliberately UNCAPPED, with a known cost accepted: the suite wall also contains one-time
    /// discovery, assembly load and JIT, so this over-attributes them to per-test dispatch. The
    /// direction is safe (it only ever widens a budget), but on a small suite where one mutant
    /// covers nearly all of it, a genuine hang takes ~8s to die instead of 1.5s — wall spent on
    /// a mutant that was going to be Killed anyway. Cap only if a corpus target shows it hurting.
    /// </para>
    /// Clamped at 0: a suite whose wall reads below the sum of its own cases (parallel test
    /// execution) has no dispatch cost to attribute, and a negative term would shrink budgets.
    /// </summary>
    public double PerTestMs { get; }

    /// <summary>What the coverage pass says this mutant's covering tests cost: their summed
    /// baseline PLUS the per-test dispatch of that many tests — the term
    /// <see cref="AdaptiveMs"/> scales by the headroom, named. An unmeasured test contributes
    /// only its dispatch, which is what the budget arithmetic wants (it floors) but NOT what
    /// the drift watch wants — see <see cref="TryPredictedMs"/>.</summary>
    public double PredictedMs(IReadOnlyList<string> coveringTests) =>
        coveringTests.Sum(u => caseMs.GetValueOrDefault(u)) + PerTestMs * coveringTests.Count;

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

        predictedMs += PerTestMs * coveringTests.Count;
        return coveringTests.Count > 0;
    }

    /// <summary>The mutant's total budget: headroom × the prediction for its covering set,
    /// floored and ceilinged.</summary>
    public int AdaptiveMs(IReadOnlyList<string> coveringTests) =>
        (int)Math.Clamp(BaselineHeadroom * PredictedMs(coveringTests), MutantBudgetFloorMs, ceilingMs);

    /// <summary>Inactivity window for PRG-capable workers: a hang is SILENCE (no test
    /// completing), so it only needs to cover the single slowest covering test's mutated
    /// runtime (same headroom) — independent of how many tests cover the mutant. This is what
    /// lets a 200-covering-test mutant keep a 10s total budget while a hang inside it is
    /// still killed in ~2s. Carries no <see cref="PerTestMs"/> term for the same reason: it is
    /// a per-TEST window, not a sum, so the n-scaling error was never in it.</summary>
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
