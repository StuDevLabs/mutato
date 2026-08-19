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
/// Pure arithmetic over what the sweep already holds — elapsed, the covering set's predicted
/// cost, the worker identity — so it is unit-testable without a sweep, in the
/// <see cref="SweepBudget"/> style.
/// </summary>
internal sealed class DriftDetector
{
    // Tolerance band on the excess (elapsed − predicted): absolute + relative, the device
    // numerics libraries use for exactly this "small values need an absolute tolerance, large
    // values need a relative one" problem. 500ms late is damning on a 20ms rerun and noise on
    // a 10s one. ToleranceAbsMs is deliberately PipelineSlackMs's scale.
    private const double ToleranceAbsMs = 500;
    private const double ToleranceRel = 0.10;
    // Sustained-shift window: the MEDIAN of the last N completed reruns must clear the band.
    // A median, not a mean or a last-value, so one legitimately-slower mutated path — or one
    // noisy rep — cannot fire it, while a real leak (which moves EVERY rep) walks straight
    // through. Fewer than N observations cannot fire at all, so a cold worker needs no
    // special-casing.
    private const int Window = 10;
    // The ceiling-clamped blind spot: where 4×baseline > --timeout the budget sits near the
    // healthy cost, so returning drift converts straight into cooperative timeouts and never
    // produces the completed run the window needs. The tell that separates that from a real
    // hang: a hang is a property of a MUTANT, whereas consecutive timeouts on DISTINCT
    // mutants are a property of the WORKER.
    public const int BurstK = 3;

    private readonly Queue<double> window = new();
    private readonly List<int> burst = new();

    /// <summary>How far one completed rerun overshot its prediction, in tolerance bands:
    /// &gt; 1 means the excess cleared both the absolute and the relative allowance.</summary>
    public static double Score(long elapsedMs, double predictedMs) =>
        (elapsedMs - predictedMs) / (ToleranceAbsMs + ToleranceRel * predictedMs);

    /// <summary>Feed a run that COMPLETED (a `RES` the sweep is scoring on its test results).
    /// True when this worker has sustainably drifted and should be recycled. A null
    /// <paramref name="predictedMs"/> — a mutant whose covering set the coverage pass did not
    /// measure — is not a measurement: there is nothing to compare against, and treating
    /// "unknown" as "slow" would recycle a healthy worker every window. A MEASURED zero is not
    /// that, and is scored normally: baselines are serialised to one decimal, so an instant test
    /// legitimately reads back as 0.0, and the score is deliberately pure-excess at a zero
    /// prediction rather than undefined. See <see cref="SweepBudget.TryPredictedMs"/>.</summary>
    public bool Completed(long elapsedMs, double? predictedMs)
    {
        burst.Clear();   // a completed run breaks a timeout burst: this worker still finishes work
        if (predictedMs is not { } predicted)
        {
            return false;
        }

        window.Enqueue(Score(elapsedMs, predicted));
        if (window.Count > Window)
        {
            window.Dequeue();
        }

        return window.Count == Window && Median() > 1;
    }

    /// <summary>A run that completed but whose cost is not comparable to the prediction — the
    /// covering set under-ran, so fewer tests ran than the baseline sums. It teaches the window
    /// nothing, but it does break a timeout burst.</summary>
    public void CompletedUnmeasurable() => burst.Clear();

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

    private double Median()
    {
        var s = window.Order().ToArray();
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
/// <see cref="WorkerEntry.RecurringMissThreshold"/> at all; <paramref name="WorstName"/> and
/// <paramref name="WorstCount"/> are the loudest single name and how many times it missed —
/// a version skew is the actionable part, so the name is carried in full.
/// <para>
/// <paramref name="WorstCount"/> is a FLOOR at decade resolution, not a tally: a worker announces
/// at 100, 1,000, 10,000 … so 1,000 here means "somewhere between 1,000 and 9,999". That is the
/// price of the push-only design, and the scale is the whole information content — 100 and 10,000
/// are the two points the whole signal was calibrated between. Every surface says "at least".
/// </para></summary>
internal readonly record struct BindRecurrence(int Workers, string? WorstName, int WorstCount);
