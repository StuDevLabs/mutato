namespace Mutato.Cli;

/// <summary>
/// The cold one-shot's exit-code contract. A one-shot subprocess has no IPC peer, so the verdict
/// rides the exit code. Everything non-zero is a kill — the codes exist to say WHY in the report,
/// not to change the verdict, so an unrecognised non-zero (a runtime abort, a native crash, a
/// mutated <c>Environment.Exit</c>) still lands on "killed" and needs no special case.
/// </summary>
internal static class ColdVerdict
{
    /// <summary>The whole suite ran and stayed green — the mutant is a survivor.</summary>
    public const int Survived = 0;
    /// <summary>The one-shot crashed before it could report (the mutant took the runner down).</summary>
    public const int Crashed = 1;
    /// <summary>A test failed. The common kill, and with the first-failure bail the fast one.</summary>
    public const int TestFailed = 2;
    /// <summary>Discovery found no tests, from a deployment the baseline discovered fine.</summary>
    public const int DiscoveryEmpty = 3;
    /// <summary>The cooperative deadline elapsed mid-suite: no failure, but no clean green either.</summary>
    public const int Incomplete = 4;
    /// <summary>No test completed for the stall window — a hang the checkpoints could not see. Shares
    /// the warm host's overstay-exit code so both paths report the same way.</summary>
    public const int Stalled = 87;

    /// <summary>The exit code says THAT a test failed; this stderr line says WHICH (#467), so a cold
    /// kill carries the same <c>killedBy</c>/<c>statusReason</c> provenance a warm one does. Only
    /// mutato's own cold workers write it; a bare exec's kill stays attributed to its exit code.</summary>
    private const string KilledByMarker = "mutato-killed-by\t";

    /// <summary>Written after the killed-by lines when the worker ran every test, because all it saw
    /// were failures on snapshot files: the rest of the suite has already been answered for.</summary>
    public const string SuiteFinishedLine = "mutato-suite-finished";

    /// <summary>How many tests a cold worker got through, for the run trace. A verdict never reads it.</summary>
    private const string TestsRunMarker = "mutato-tests-run\t";

    public static string FormatTestsRun(int passed, int failed) => $"{TestsRunMarker}{passed}\t{failed}";

    public static (int Passed, int Failed)? ParseTestsRun(string line)
    {
        if (!line.StartsWith(TestsRunMarker, StringComparison.Ordinal))
        {
            return null;
        }

        var f = line[TestsRunMarker.Length..].TrimEnd('\r').Split('\t');
        return f.Length == 2 && int.TryParse(f[0], out var passed) && int.TryParse(f[1], out var failed)
            ? (passed, failed)
            : null;
    }

    /// <summary>The start of the line a cold worker writes as it gives up on a stalled suite, naming the
    /// tests in flight.</summary>
    public const string StallLinePrefix = "mutato: cold run stalled";

    public static string FormatKilledBy(string uid, string? detail) =>
        KilledByMarker + WorkerProtocol.OneField(uid) + "\t" + WorkerProtocol.OneField(
            detail,
            WorkerProtocol.MaxDetailChars)
        + (SnapshotFiles.NameIn(detail) is { } snapshot ? "\t" + snapshot : "");

    /// <summary>The first killed-by line in a one-shot's stderr, or null when it wrote none.</summary>
    public static (string Uid, string? Detail, string? SnapshotFile)? ParseKilledBy(string? stderr)
    {
        if (stderr is null)
        {
            return null;
        }

        foreach (var line in stderr.Split('\n'))
        {
            if (!line.StartsWith(KilledByMarker, StringComparison.Ordinal))
            {
                continue;
            }

            var f = line.TrimEnd('\r')[KilledByMarker.Length..].Split('\t');
            if (f[0].Length > 0)
            {
                return (f[0], f.Length > 1 && f[1].Length > 0
                    ? f[1]
                    : null, f.Length > 2 && f[2].Length > 0 ? f[2] : null);
            }
        }
        return null;
    }
}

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
/// <param name="StallMs">How long a cold run may go without ANY test completing before the child
/// gives up on itself. 0 = off (no baseline per-test timings to size it from). This is the only one
/// of these numbers that catches a mutant parked in an uncancellable wait: the woven checkpoints need
/// the stuck thread to execute IL, and it executes none — see the Polly `ObjectPool.Get` mutants,
/// which park a test on a raw <c>ManualResetEvent.WaitOne()</c> forever at ~8% process CPU (so
/// process-level idleness detects nothing either). Silence is the one signal left.</param>
internal readonly record struct ColdBudget(int EstimatedRunMs, int DeadlineMs, int HardKillMs, int StallMs)
{
    /// <summary>Multiple of one clean suite run that a mutated run may take before we call it hung.</summary>
    private const double BaselineHeadroom = 4.0;
    /// <summary>Fixed slack for what a fresh process pays and a warm host does not: process start,
    /// assembly load, and JIT of the whole suite from cold. Small because the headroom already covers
    /// it: on the nine real targets measured, every cold run that finished stayed well inside the
    /// budget, the closest being Shouldly's 13.4 s against 26 s. A single hung mutant holds the whole
    /// run open for this budget: Polly sat 43 s on one whose suite takes 5 s (#397).</summary>
    private const int ColdStartSlackMs = 5_000;
    /// <summary>Floor: 4× a fast suite is a couple of seconds, and the guard must never fire on
    /// ordinary variance — a loaded box, a GC pause, a mutant that legitimately slows a path. A false
    /// timeout costs a wrong verdict, so the floor keeps a wide margin: across 6,120 green cold runs in
    /// this box's traces on suites whose 4 × wall + slack sits under 10 s, the slowest took 4.1 s. It is
    /// also what one hung cold mutant costs a small suite: at 20 s it was half of Stateless's 34 s run
    /// (#566).</summary>
    private const int DeadlineFloorMs = 10_000;
    /// <summary>Cap: past this, continuing to wait is worse than scoring the mutant a timeout — unless
    /// one clean cold run of the suite already comes near it (see <see cref="CapEstimateMultiple"/>).</summary>
    private const int DeadlineCapMs = 110_000;
    /// <summary>The cap never sits below this multiple of the estimated cold run. A fixed cap is a
    /// false kill on a suite whose clean cold run takes most of it: NodaTime's green cold runs take
    /// 84–97 s at load ~20, and at load ~268 its coverage pass measured 163 s and 38 of the first 40
    /// cold mutants hit the 110 s hard kill and were scored timeouts, survivors included (#566). Three,
    /// because the slowest green cold run in this box's traces on suites estimated at 20 s or more
    /// took 2.27 × its estimate (3,626 runs; dotnet-outdated, whose tests spawn dotnet).</summary>
    private const int CapEstimateMultiple = 3;
    /// <summary>How long after the cooperative deadline should have fired we kill the process
    /// ourselves. Only reached when the mutant hangs somewhere the woven checkpoints cannot see (a
    /// blocked await, a native call), so it trails the deadline instead of being a flat wall.</summary>
    private const int HardKillGraceMs = 5_000;
    /// <summary>Roughly what a fresh test process costs before the first test runs. Charged on top of
    /// the suite wall when estimating what rerouting a mutant to cold will spend.</summary>
    private const int ProcessStartMs = 1_500;
    /// <summary>Multiple of ONE WHOLE SUITE RUN that silence must exceed before it counts as a stall.
    /// The suite wall is the right reference because it bounds every legitimate quiet stretch: no
    /// single test can run longer than the run that contains it, so silence lasting longer than a
    /// whole clean run means nothing is progressing.
    /// <para>
    /// Deliberately NOT the slowest per-test baseline timing. Those are accumulated per test CASE, and
    /// a data-driven theory sums every row into one case — Polly has cases totalling 8s+ whose
    /// individual rows are milliseconds apart, which sized the window at the deadline and made the
    /// guard inert. A theory reports each row, so rows keep the run audibly alive anyway.
    /// </para></summary>
    private const double StallHeadroom = 2.0;
    /// <summary>Floor on the silence window, so the stall guard never fires on a GC pause or a
    /// momentarily starved thread pool on a loaded box.</summary>
    private const int StallFloorMs = 5_000;

    /// <summary>What a clean cold run is expected to take, for telling a hang far past it from one a busy machine
    /// could have caused (#612): <see cref="EstimatedRunMs"/>, or 0 when the baseline wall was never measured and the
    /// estimate is only the process start.</summary>
    public int ExpectedRunMs => EstimatedRunMs > ProcessStartMs ? EstimatedRunMs : 0;

    /// <summary>Size the budgets off <paramref name="baselineWallMs"/> — the measured wall time of one
    /// full unmutated suite run. A zero/unknown measurement falls back to the floor and leaves the
    /// stall guard off rather than guessing a window: a window shorter than the suite's own quiet
    /// stretches would turn survivors into false kills.</summary>
    public static ColdBudget For(double baselineWallMs)
    {
        var wall = Math.Max(0, baselineWallMs);
        var estimate = (int)wall + ProcessStartMs;
        var cap = Math.Max(DeadlineCapMs, (double)CapEstimateMultiple * estimate);
        var deadline = (int)Math.Clamp(BaselineHeadroom * wall + ColdStartSlackMs, DeadlineFloorMs, cap);
        // Capped at the deadline: past that the deadline and then the hard kill take over, so a stall
        // window beyond it could never fire first anyway.
        var stall = wall <= 0 ? 0 : (int)Math.Clamp(StallHeadroom * wall, StallFloorMs, deadline);
        return new ColdBudget(
            EstimatedRunMs: estimate,
            DeadlineMs: deadline,
            HardKillMs: deadline + HardKillGraceMs,
            StallMs: stall);
    }
}
