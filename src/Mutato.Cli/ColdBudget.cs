namespace Mutato.Cli;

/// <summary>
/// What one cold one-shot is expected to cost, and how long it is allowed to take before the run
/// stops waiting on it. A cold mutant replays the WHOLE suite in a fresh process, so every number
/// here derives from one measurement: the wall time of the baseline coverage pass, which is exactly
/// that — the whole suite, run once, unmutated.
/// <para>
/// It is deliberately NOT the sum of the per-test durations. A parallel suite finishes in a fraction
/// of that sum (Polly: 4.3s of wall against 24s+ of summed test time), so sizing a timeout off the
/// sum inflates it by roughly however many tests run at once. That is how a 4-second suite ended up
/// with a 110s deadline and a 120s hard kill: the last two mutants of a 381-mutant run sat there for
/// two minutes each, which is what got reported as a hang on Polly. Sizing off the wall keeps the
/// worst-case tail proportional to the suite it is testing.
/// </para>
/// </summary>
internal readonly record struct ColdBudget(int EstimatedRunMs, int DeadlineMs, int HardKillMs)
{
    /// <summary>Multiple of one clean suite run that a mutated run may take before we call it hung.</summary>
    private const double BaselineHeadroom = 4.0;
    /// <summary>Fixed slack for what a fresh process pays and a warm host does not: process start,
    /// assembly load, and JIT of the whole suite from cold.</summary>
    private const int ColdStartSlackMs = 15_000;
    /// <summary>Floor: 4× a fast suite is a couple of seconds, and the guard must never fire on
    /// ordinary variance — a loaded box, a GC pause, a mutant that legitimately slows a path. A false
    /// timeout costs a wrong verdict, so the floor is generous on purpose.</summary>
    private const int DeadlineFloorMs = 30_000;
    /// <summary>Cap: past this, continuing to wait is worse than scoring the mutant a timeout.</summary>
    private const int DeadlineCapMs = 110_000;
    /// <summary>How long after the cooperative deadline should have fired we kill the process
    /// ourselves. Only reached when the mutant hangs somewhere the woven checkpoints cannot see (a
    /// blocked await, a native call), so it trails the deadline instead of being a flat wall.</summary>
    private const int HardKillGraceMs = 10_000;
    /// <summary>Roughly what a fresh test process costs before the first test runs. Charged on top of
    /// the suite wall when estimating what rerouting a mutant to cold will spend.</summary>
    private const int ProcessStartMs = 1_500;

    /// <summary>Size the budgets off <paramref name="baselineWallMs"/> — the measured wall time of one
    /// full unmutated suite run. A zero/unknown measurement falls back to the floor.</summary>
    public static ColdBudget For(double baselineWallMs)
    {
        var wall = Math.Max(0, baselineWallMs);
        var deadline = (int)Math.Clamp(BaselineHeadroom * wall + ColdStartSlackMs, DeadlineFloorMs, DeadlineCapMs);
        return new ColdBudget(
            EstimatedRunMs: (int)wall + ProcessStartMs,
            DeadlineMs: deadline,
            HardKillMs: deadline + HardKillGraceMs);
    }
}
