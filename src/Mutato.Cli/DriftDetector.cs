namespace Mutato.Cli;

/// <summary>
/// The warm phase's drift watch, one per worker process (#293 → #296/#297). #259's inflated
/// verdicts came from a per-mutant budget sized off the coverage pass with no term for a
/// worker that got ~0.15s slower on every rerun: past the crossover the host fabricated
/// `Killed (cooperative timeout)` on mutants doing nothing wrong. The root cause is fixed
/// (#298/PR #311), so this is not a defence against an active bug — it is the thing that
/// says so loudly if the class ever returns.
/// <para>
/// Deliberately NOT a budget term. Absorbing drift into a growing budget would re-create the
/// invisibility that let the bug survive for months, and it is the only shape in which "can a
/// hang inflate its own budget" is even askable. <see cref="SweepBudget"/> keeps every term
/// exactly as it was; this only ever shortens a WORKER's life, never lengthens a MUTANT's
/// clock. Precedent: every tool surveyed in #295 (StrykerJS, PIT, Surefire, NCrunch,
/// pytest-xdist) recycles the worker rather than fixing the budget around it.
/// </para>
/// Fires on a TREND, not a level (#329/#333). Drift is a cost that RISES; contention is a flat
/// multiplier, and the level test that shipped first could not tell them apart — its only
/// demonstrated true positive was monotonic while both its demonstrated false positives were
/// levels, which is a test whose signal and whose noise are the same shape. Recycle is also the
/// wrong remedy for the flat case by #320's own argument: it spends more of the resource that is
/// already short. Telling the two apart takes both halves of <see cref="Trend"/>: a difference of
/// medians for the height, and a correction for the WIDTHS the queue order sweeps the window
/// through — a multiplier does not read the same on a 20ms covering set as on a 3s one.
/// <para>
/// Pure arithmetic over what the sweep already holds — elapsed, the covering set's predicted
/// cost, the worker identity — so it is unit-testable without a sweep, in the
/// <see cref="SweepBudget"/> style.
/// </para>
/// </summary>
internal sealed class DriftDetector
{
    // Tolerance band on the excess (elapsed − predicted): absolute + relative, the device
    // numerics libraries use for exactly this "small values need an absolute tolerance, large
    // values need a relative one" problem. ToleranceAbsMs is deliberately PipelineSlackMs's scale.
    //
    // Under a difference of medians a constant offset cancels, so the absolute term looks
    // redundant here and is not: the observations inside one window are DIFFERENT mutants with
    // different predictions, and without it the trend would be a difference of raw milliseconds
    // taken across covering sets of wildly different width — one slow mutant's honest cost read
    // as growth. The band no longer means "how late is damning"; it is the unit in which growth
    // is measured, and what it buys is that a 20ms covering set and a 3s one are comparable.
    //
    // What it does NOT buy is a score that is independent of the prediction, which is a different
    // claim and a false one: see Leverage, and the correction in Trend that removes what the band
    // leaves behind.
    private const double ToleranceAbsMs = 500;
    private const double ToleranceRel = 0.10;
    // Sustained-GROWTH window: median(newest N/2) − median(oldest N/2) over the last N completed
    // reruns must clear one band. Medians, not an OLS slope (one outlier swings the fire
    // decision, which is exactly what a median was picked to prevent), not Theil–Sen (a
    // pairwise-slope loop against this file's pure-arithmetic culture) and not Mann–Kendall (no
    // magnitude term at all — it would fire on a 2ms/rep rise). Fewer than N observations cannot
    // fire at all: a window that is not full decides nothing, and the worker's opening completed
    // run is not one of the N either (see Completed).
    //
    // Sensitivity floor, written down rather than asserted away: half-vs-half puts the two
    // medians W/2 reps apart, so a rise of d bands/rep reads d × W/2 and fires only above
    // 1 ÷ (W/2) = 0.2 bands/rep — roughly 100ms/rep against a 500ms band. #259's 150ms/rep
    // clears that by 1.5×; a hypothetical 30ms/rep leak does not, and accumulates ~1200ms over a
    // 40-rerun lane — under the 1500ms budget floor, but not comfortably under a tight budget.
    // That residual is the known cost of this window. A 20-window was rejected: Giraffe averages
    // ~40 completed runs per lane and NSubstitute ~29, so it would fire at most once or twice
    // per lane and take twice as long to say anything.
    private const int Window = 10;
    private const int HalfWindow = Window / 2;
    // The ceiling-clamped blind spot: where 4×baseline > --timeout the budget sits near the
    // healthy cost, so returning drift converts straight into cooperative timeouts and never
    // produces the completed run the window needs. The tell that separates that from a real
    // hang: a hang is a property of a MUTANT, whereas consecutive timeouts on DISTINCT
    // mutants are a property of the WORKER.
    public const int BurstK = 3;

    // The raw pair, not the score: Trend needs the prediction as well, because what separates
    // growth from width is what the widths themselves did across the window.
    private readonly Queue<(long ElapsedMs, double PredictedMs)> window = new();
    private readonly List<int> burst = new();
    private bool warm;

    /// <summary>How far one completed rerun overshot its prediction, in tolerance bands. The
    /// per-observation quantity the window differences — a level, which on its own decides
    /// nothing (#333): a healthy wide mutant can read over 1 from position and contention alone
    /// (see <see cref="SweepBudget"/>).</summary>
    public static double Score(long elapsedMs, double predictedMs) =>
        (elapsedMs - predictedMs) / (ToleranceAbsMs + ToleranceRel * predictedMs);

    /// <summary>What a PROPORTIONAL overshoot reads at this prediction. The identity is exact:
    /// <c>Score = (excess ÷ predicted) × Leverage(predicted)</c>, so a flat multiplier — which
    /// holds <c>excess ÷ predicted</c> constant by definition — produces scores that are this
    /// factor and nothing else. It runs from ~0 on a 20ms covering set to 1 ÷ ToleranceRel = 10
    /// on a huge one, because the band's absolute half stops being the binding term: a 2× on a
    /// 3s prediction reads 3.75 bands while the same 2× on a 20ms one reads 0.04. That spread is
    /// the confound <see cref="Trend"/> removes, and the band cannot remove it — it is what
    /// creates it.</summary>
    private static double Leverage(double predictedMs) =>
        predictedMs / (ToleranceAbsMs + ToleranceRel * predictedMs);

    /// <summary>Feed a run that COMPLETED (a `RES` the sweep is scoring on its test results).
    /// True when this worker has sustainably drifted and should be recycled. A null
    /// <paramref name="predictedMs"/> — a mutant whose covering set the coverage pass did not
    /// measure — is not a measurement: there is nothing to compare against, and treating
    /// "unknown" as "slow" would recycle a healthy worker every window. A MEASURED zero is not
    /// that, and is scored normally: baselines are serialised to one decimal, so an instant test
    /// legitimately reads back as 0.0, and the score is deliberately pure-excess at a zero
    /// prediction rather than undefined. See <see cref="SweepBudget.TryPredictedMs"/>.
    /// <para>
    /// A worker's FIRST completed run is not scored either. #329 measured a freshly-spawned
    /// lane's opening `RUN` at 3.26× steady state on the widest covering set and 19× on a narrow
    /// one, and LPT hands that slot to the widest mutant in the catalogue — it is a measurement
    /// of process startup, not of the thing being watched (the same argument as the null-baseline
    /// skip). It still breaks a burst — the worker did finish work — it just teaches the window
    /// nothing.
    /// </para>
    /// <para>
    /// What that buys is a SLOT, not an immunity, and the difference is worth stating because
    /// #333 claimed the larger one: a scored opening run would sit in the oldest half, where the
    /// median is outlier-immune, so an 18-band observation moves that median by exactly one rank
    /// and has rolled out of a 10-window by the run after the one where it could matter. The
    /// window simply spans ten REAL reps instead of nine. Its direction is the safety property —
    /// always the oldest observation, so scoring it could only ever LOWER the trend. A cold
    /// opening run cannot fabricate one.
    /// </para></summary>
    public bool Completed(long elapsedMs, double? predictedMs)
    {
        burst.Clear(); // a completed run breaks a timeout burst: this worker still finishes work
        if (!Warmed() || predictedMs is not { } predicted)
        {
            return false;
        }

        window.Enqueue((elapsedMs, predicted));
        if (window.Count > Window)
        {
            window.Dequeue();
        }

        return window.Count == Window && Trend() > 1;
    }

    /// <summary>A run that completed but whose cost is not comparable to the prediction — the
    /// covering set under-ran, so fewer tests ran than the baseline sums. It teaches the window
    /// nothing, but it does break a timeout burst — and it spends the cold-start excuse, because
    /// the startup cost was paid by whichever run went first regardless of whether that run's
    /// cost was comparable to anything.</summary>
    public void CompletedUnmeasurable()
    {
        burst.Clear();
        Warmed();
    }

    /// <summary>False exactly once per worker — on its opening completed run — and true forever
    /// after.</summary>
    private bool Warmed()
    {
        bool was = warm;
        warm = true;
        return was;
    }

    /// <summary>Feed a cooperative timeout. True once K DISTINCT mutants have timed out back to
    /// back in this worker with no completed run between — the sweep then recycles it. Scoped to
    /// recycle alone (#320/#326): requeue-once is now unconditional on every coop-timeout, so by
    /// the time a burst fires each of its mutants has already been re-queued on its own account,
    /// and the burst has no work left to do but retire the worker.</summary>
    public bool CoopTimeout(int mutantId)
    {
        if (!burst.Contains(mutantId))
        {
            burst.Add(mutantId);
        }

        if (burst.Count < BurstK)
        {
            return false;
        }

        burst.Clear();
        return true;
    }

    /// <summary>The growth across a full window, in tolerance bands: the newest half's median
    /// less the oldest half's, LESS whatever of that growth the window's own widths already
    /// explain. A flat multiplier — contention's signature, measured at a flat 2.0× across 428
    /// Giraffe mutants (#329) — then cancels to 0 however far over the band the observations sit
    /// AND in whatever order the queue happened to hand them over.
    /// <para>
    /// The correction is not optional and the difference of medians alone is not enough — the gap
    /// this shape nearly landed with (review of PR #338): <see cref="Score"/> is flat only
    /// when the predictions are, and inside one window they are DIFFERENT mutants. A window whose
    /// predictions ascend 20ms → 3s reads a pure 2.0× as ~1.4 bands of growth with nothing
    /// drifting at all. That is not hypothetical ordering: the isolation audit's queue is
    /// deliberately SPT/ascending (#170, so it cannot reproduce the first pass's lane composition)
    /// and a floor-tied primary queue can take the same shape.
    /// </para>
    /// Why subtracting works, exactly rather than approximately: <c>Score = overshoot ×
    /// Leverage</c> and medians commute with a positive scale, so under a flat multiplier
    /// <c>median(score) = overshoot × median(leverage)</c> in BOTH halves — the growth is
    /// <c>overshoot × leverage-growth</c> on the nose, and taking it off leaves 0 for any
    /// multiplier, not just the measured 2.0×.
    /// <para>
    /// Both factors are clamped at 0 so the correction can only ever WITHHOLD a fire, never cause
    /// one. Under LPT the widths DESCEND, so the leverage growth is negative and an unclamped
    /// subtraction would ADD its magnitude — a fresh way to fabricate a recycle out of queue
    /// order, which is this bug mirrored. The cost is stated instead of hidden: in a window whose
    /// widths are rising, real drift is subtracted along with the multiplier and the watch is
    /// duller there. It is a SLIDING window, so the next one whose widths are flat or falling
    /// sees that drift undiminished.
    /// </para></summary>
    private double Trend()
    {
        var xs = window.ToArray(); // a Queue enumerates oldest-first, which is the whole point
        Span<double> scores = stackalloc double[Window];
        Span<double> leverage = stackalloc double[Window];
        for (int i = 0; i < Window; i++)
        {
            scores[i] = Score(xs[i].ElapsedMs, xs[i].PredictedMs);
            leverage[i] = Leverage(xs[i].PredictedMs);
        }

        return Growth(scores) - Overshoot(xs) * Math.Max(0, Growth(leverage));
    }

    /// <summary>Newest half's median less the oldest half's, over an oldest-first window.</summary>
    private static double Growth(ReadOnlySpan<double> xs) =>
        Median(xs[(Window - HalfWindow)..]) - Median(xs[..HalfWindow]);

    /// <summary>The window's multiplier, robustly: the median of <c>excess ÷ predicted</c>. Priced
    /// from the window itself rather than from #329's measured 2.0× so that a 3× machine cancels
    /// as exactly as a 2× one.
    /// <para>
    /// Estimated ONLY from predictions at or above the absolute allowance, because below it a
    /// ratio is not a multiplier: a 5ms covering set carrying 300ms of fixed dispatch reads 60×,
    /// and letting that price the correction would subtract tens of bands and silence the watch
    /// on exactly the fast suites #259 was found on. Fixed overhead is what the band's absolute
    /// half is for, and the leverage it produces is correspondingly tiny. A window with no
    /// qualifying observation gets no correction, and needs little: under the allowance, leverage
    /// itself spans at most 0.91, so a flat multiplier there cannot reach the threshold below
    /// ~2.1× — above #329's measured 2.0×, and the residual this design accepts.
    /// </para>
    /// Clamped at 0: a window running FASTER than predicted has no multiplier to subtract, and a
    /// negative one would raise the trend.</summary>
    private static double Overshoot(ReadOnlySpan<(long ElapsedMs, double PredictedMs)> xs)
    {
        Span<double> ratios = stackalloc double[xs.Length];
        int n = 0;
        foreach (var (elapsedMs, predictedMs) in xs)
        {
            if (predictedMs >= ToleranceAbsMs)
            {
                ratios[n++] = (elapsedMs - predictedMs) / predictedMs;
            }
        }

        return n == 0 ? 0 : Math.Max(0, Median(ratios[..n]));
    }

    private static double Median(ReadOnlySpan<double> xs)
    {
        Span<double> s = stackalloc double[xs.Length];
        xs.CopyTo(s);
        s.Sort();
        return s.Length % 2 == 1 ? s[s.Length / 2] : 0.5 * (s[s.Length / 2 - 1] + s[s.Length / 2]);
    }
}

/// <summary>Why a lane retired its worker mid-sweep — the two shapes of the same finding, kept
/// apart because they are read differently: sustained drift is the worker getting slower at work
/// it completes, a timeout burst is the worker no longer completing work at all.</summary>
internal enum DriftVerdict
{
    None,
    SustainedDrift,
    TimeoutBurst,
}

/// <summary>What the run's drift watch actually did — the machine-readable surface the CI
/// guard (#302) asserts is all zeros on a healthy run, and the numbers behind the summary note
/// and the trust banner. <paramref name="Requeued"/> is independent of the other two since
/// #320: requeue-once fires on every coop-timeout, so a squeezed run reports requeues and no
/// recycles at all.</summary>
internal readonly record struct WarmRecycles(int Drift, int Burst, int Requeued)
{
    /// <summary>The RUN's total across every sweep it ran, which is what a claim about "this run"
    /// has to be measured against: the isolation audit is a second sweep over the same pool, so a
    /// worker it retires is a worker this run retired.</summary>
    public WarmRecycles Plus(WarmRecycles other) =>
        new(Drift + other.Drift, Burst + other.Burst, Requeued + other.Requeued);
}

/// <summary>What the run's workers reported about assembly names they kept failing to bind
/// (#323/#334) — the FIELD half of the guard #302 built for CI, on the same number
/// (<c>RerunDriftGuardTests.WorstRepeatedMiss</c>) so the two cannot mean different things.
/// <para>
/// REPORT ONLY. The drift watch owns recycle, and duplicating the remedy on a mechanism-specific
/// signal would fire on targets whose resolver behaviour nobody has measured — #320's argument
/// against treating a symptom with the wrong instrument, and the reason this stays a sentence.
/// </para>
/// <paramref name="Workers"/> is how many warm workers crossed
/// <see cref="LastChanceResolver.RecurringMissThreshold"/> at all; <paramref name="WorstName"/> and
/// <paramref name="WorstCount"/> are the loudest single name and how many times it missed —
/// a version skew is the actionable part, so the name is carried in full.
/// <para>
/// <paramref name="WorstCount"/> is a FLOOR at decade resolution, not a tally: a worker announces
/// at 100, 1,000, 10,000 … so 1,000 here means "somewhere between 1,000 and 9,999". That is the
/// price of the push-only design, and the scale is the whole information content — 100 and 10,000
/// are the two points the whole signal was calibrated between. Every surface says "at least".
/// </para></summary>
internal readonly record struct BindRecurrence(int Workers, string? WorstName, int WorstCount);
