namespace Mutato.Cli;

/// <summary>
/// The warm phase's per-mutant budget arithmetic, sized from the coverage pass's baseline
/// timings. TIGHT by design: a mutant's covering tests take ~their baseline time unless the
/// mutant hangs, so budget = 4× the PREDICTION (headroom for a legitimately-slower mutated
/// path) floored at 1.5s and ceilinged at --timeout (default 10s). Hangs are then killed in
/// ~1.5–10s instead of a flat 10s everywhere. Pure arithmetic over the baseline dictionaries —
/// <see cref="WarmSweep"/> holds one instance and asks per mutant.
/// <para>
/// The prediction has TWO terms (#320/#326). Summing per-test baselines alone has no term for
/// what dispatching n tests costs, which the per-test durations never contain: a filtered warm
/// rerun on Giraffe fits `9.8ms + 0.662·n + 0.009·Σbaseline` over n = 1…417 (#329, measured
/// directly). <see cref="PerTestMs"/> derives that per-test cost from the coverage pass and
/// reads 0.44ms/test on the same target, against the measured 0.66 — within 1.5×, so the
/// coverage pass is a fair source and there is nothing to re-source.
/// </para>
/// <para>
/// What the term buys is a BUDGET correction, and only that. Giraffe's widest mutant (287
/// covering tests, 569ms of baselines) records ~1394ms in a real default run, which was 61% of
/// its pre-#326 budget of 4 × 569 = 2276ms; the engine's own 1.83× oversubscription then
/// fabricated coop-timeouts on exactly the widest-coverage mutants (the ones whose survival is
/// most informative). The term takes that reading to 50%, under the ~55% line above which
/// 1.83× fabricates. What it is NOT is a correction for the 1394 itself: #320 read that as
/// 825ms of per-test dispatch (2.85ms/test) and #326 expected this term to recover it, but
/// #329 measured the pieces and only the smallest of them is a per-test cost —
/// `212ms steady × 3.26 (the first RUN in a freshly-spawned lane, which LPT hands the widest
/// covering set) × 2.00 (11 warm lanes on 12 cores) = 1382ms`, against the 1381ms that mutant
/// records. The 212ms steady IS the size-scaling part, and it is the part this term already
/// predicts: the fit puts it at `9.8 + 0.662×287 + 0.009×569` ≈ 205ms. What does not scale
/// with covering-set size is the 1394's whole 6.6× margin over it — the 3.26 is per-worker and
/// one-time, the 2.00 is the machine. So the excess the drift watch still reads on a wide
/// mutant is position and contention, not width — at `--workers 1` no run in the catalogue
/// clears the band — and it was never a term's question. #333/#336 settled it in the watch
/// instead: it fires on the GROWTH in that excess, so a cold opening run is excluded and a
/// contended level cancels, whatever height it sits at. See <see cref="DriftDetector"/>.
/// See `docs/WARM-HOST-RERUN-COST.md`.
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
    // The least headroom the --timeout ceiling may leave over a prediction: the warm-lane
    // contention factor #329 measured (11 lanes on 12 cores read 2.00×). Below it the ceiling
    // starts killing unmutated covering tests.
    private const double MinHeadroom = 2.0;
    private const int MutantBudgetFloorMs = 1500;

    /// <summary>The least --timeout, in whole seconds, that clears <see cref="MutantBudgetFloorMs"/>: a ceiling under the
    /// floor leaves no budget between the two, and a run is refused before it starts.</summary>
    internal const int MinTimeoutSec = (MutantBudgetFloorMs + 999) / 1000;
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
        SetupMs = ColdBudget.For(suiteWallMs).DeadlineMs;
    }

    /// <summary>The set-up a warm run may spend on top of its budget (#820): the time with no test running, before
    /// its first, between classes, and after its last. The worker's budget counts only the time a test runs, because a
    /// run builds its class fixtures again, and a fixture can take seconds with no test to report (a Testcontainers
    /// database: the inactivity window hard-killed every run of EntityFramework.Exceptions in its set-up, a false
    /// 100%). The orchestrator's ceiling on a run is this plus the budget. Sized as a cold run of the whole suite is
    /// (<see cref="ColdBudget.DeadlineMs"/>): one run's set-up is part of the whole suite's, and any warm mutant could
    /// be given a cold run that long anyway. Generous by design, and cheap: a warm mutant's own code runs in its tests,
    /// not their fixtures (one hit outside any test runs cold), and a run takes longer only when its set-up does.</summary>
    public int SetupMs
    {
        get;
    }

    /// <summary>What one test costs to DISPATCH, over and above the time it reports as its own
    /// duration: the coverage pass's whole-suite wall, less the sum of every case it measured,
    /// spread over the cases. MEASURED rather than hardcoded because dispatch cost is a property
    /// of the HOST, not of the target, so a single constant would be several-fold wrong on at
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
    public double PerTestMs
    {
        get;
    }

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

    /// <summary>The slowest of the covering tests' baselines, what <see cref="InactivityMs"/> is sized from, and
    /// whether the coverage pass measured all of them: an unmeasured one may be slower (#612).</summary>
    public bool TrySlowestMs(IReadOnlyList<string> coveringTests, out double slowestMs)
    {
        slowestMs = 0;
        foreach (var u in coveringTests)
        {
            if (!caseMs.TryGetValue(u, out var ms))
            {
                return false;
            }

            slowestMs = Math.Max(slowestMs, ms);
        }

        return coveringTests.Count > 0;
    }

    /// <summary>The least whole multiple of its own baseline that any covering test's <see cref="PerTestBudgets"/>
    /// budget allows: what a busy machine must slow a test by before the worker's watchdog ends the run on it (#612).
    /// False when the coverage pass didn't measure them all.</summary>
    public bool TryOverstayOverrun(IReadOnlyList<string> coveringTests, int mutantBudgetMs, out int overrun)
    {
        overrun = HistoryEntry.MaxOverrun;
        var budgets = PerTestBudgets(coveringTests, mutantBudgetMs);
        foreach (var (uid, budgetMs) in budgets)
        {
            if (!caseMs.TryGetValue(uid, out var ms))
            {
                overrun = 0;
                return false;
            }

            overrun = Math.Min(overrun, RunHistory.Overrun(budgetMs, Math.Max(1, (long)Math.Round(ms))));
        }

        return budgets.Length > 0;
    }

    /// <summary>The mutant's total budget: headroom × the prediction for its covering set,
    /// floored, and ceilinged at --timeout — but never below <see cref="MinHeadroom"/>× the
    /// prediction. --timeout exists to bound HANGS among cheap tests; it must not cut a budget
    /// below what the unmutated covering tests are measured to need. A ceiling under that line
    /// kills every mutant those tests cover by timeout, whatever the mutation does: ChebyshevSharp's
    /// 44 s case-study tests under the 10 s default produced 252 such kills, deterministic run to
    /// run, among them a mutated exception message on a path no test takes. The raise is STATIC
    /// (from the coverage pass), so it stays on the right side of #296.</summary>
    public int AdaptiveMs(IReadOnlyList<string> coveringTests)
    {
        var predicted = PredictedMs(coveringTests);
        return (int)Math.Clamp(BaselineHeadroom * predicted, MutantBudgetFloorMs, CeilingFor(predicted));
    }

    /// <summary>The ceiling a budget for this much predicted cost may be cut to: --timeout, raised
    /// where it would leave less than <see cref="MinHeadroom"/>× the prediction. So the ceiling
    /// still trims HEADROOM (a 3s prediction gets 10s, not 12s) but can no longer cut into the
    /// cost of the unmutated covering tests plus the contention the warm lanes add.</summary>
    private double CeilingFor(double predictedMs) => Math.Max(ceilingMs, MinHeadroom * predictedMs);

    /// <summary>The covering tests whose own measured cost alone raises the ceiling — the ones
    /// a --timeout this low would otherwise have killed unmutated — slowest first.</summary>
    public IReadOnlyList<(string Uid, double Ms)> OverCeiling() =>
        caseMs.Where(kv => MinHeadroom * kv.Value > ceilingMs)
            .OrderByDescending(kv => kv.Value).Select(kv => (kv.Key, kv.Value)).ToList();

    /// <summary>Inactivity window for PRG-capable workers: a hang is SILENCE (no test
    /// completing), so it only needs to cover the single slowest covering test's mutated
    /// runtime (same headroom) — independent of how many tests cover the mutant. This is what
    /// lets a 200-covering-test mutant keep a 10s total budget while a hang inside it is
    /// still killed in ~2s. Carries no <see cref="PerTestMs"/> term for the same reason: it is
    /// a per-TEST window, not a sum, so the n-scaling error was never in it.</summary>
    public int InactivityMs(IReadOnlyList<string> coveringTests)
    {
        double max = coveringTests.Select(u => caseMs.GetValueOrDefault(u)).DefaultIfEmpty(0).Max();
        return (int)Math.Clamp(BaselineHeadroom * max + PipelineSlackMs, MutantBudgetFloorMs,
            CeilingFor(max) + PipelineSlackMs);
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
        coveringTests.Select(u => (Uid: u, BudgetMs: TestBudgetMs(u, mutantBudgetMs))).ToArray();

    private int TestBudgetMs(string uid, int mutantBudgetMs) =>
        (int)Math.Clamp(BaselineHeadroom * caseMs.GetValueOrDefault(uid) + PipelineSlackMs, TestBudgetFloorMs,
            mutantBudgetMs);

    /// <summary>The whole multiple of its own baseline that <paramref name="uid"/>'s <see cref="PerTestBudgets"/> budget
    /// allows: what a busy machine must slow that one test by before the worker's watchdog ends the run on it, when the
    /// worker named it (#858). <see cref="TryOverstayOverrun"/> takes the least over the covering set instead, which a
    /// slow test in the set holds down even when a fast one overstayed. False when the coverage pass didn't measure it.
    /// </summary>
    public bool TryOverstayOverrunOf(string uid, int mutantBudgetMs, out int overrun)
    {
        overrun = 0;
        if (!caseMs.TryGetValue(uid, out var ms))
        {
            return false;
        }

        overrun = RunHistory.Overrun(TestBudgetMs(uid, mutantBudgetMs), Math.Max(1, (long)Math.Round(ms)));
        return true;
    }
}
