#:property TargetFramework=net10.0
using System.Diagnostics;

// E27 — cooperative fail-fast hooks for the mutation runner, proving the two
// interception points that convert a "hangs until the orchestrator timeout kills
// and respawns the worker" mutant into a fast, in-process, catchable kill:
//
//   (A) DEADLINE CHECKPOINT — extends the loop/recursion guards. The host arms a
//       per-mutant wall-clock deadline; the already-woven LoopStep/GuardStack calls
//       also check it. Catches mutants that make PROGRESS but too slowly (spin,
//       many iterations, deep recursion). Zero new seams — the checkpoints already exist.
//
//   (B) TIMEPROVIDER GUARD — a delegating TimeProvider the test's setup routes its
//       provider through. Intercepts CreateTimer/Delay AT THE REQUEST SITE and fails
//       fast when a mutant asks for a delay beyond the baseline-learned bound. This is
//       the one that addresses Polly's TimeProvider slowness — it never enters the wait,
//       so it beats CancellationToken (which Polly's native waits ignore).
//
// Both surface as MutationTimeoutException = a catchable kill; the host process lives,
// so NO respawn / re-discovery. Mechanism only; the real thing lives in MutantContext
// (netstandard2.0: deadline via Stopwatch) + a net8 Mutator.Testing GuardedTimeProvider.

Console.WriteLine("== (B) TimeProvider guard ==");
// Baseline pass: learn the legitimate footprint of the covered code.
MC.Recording = true; MC.ActiveId = 0;
var real = TimeProvider.System;                 // stand-in; a Polly test would pass FakeTimeProvider
var guarded = new GuardedTimeProvider(real, testKey: 42);
await RetryWithBackoff(guarded, badFactor: 1);
MC.CommitBaseline(42);
MC.Recording = false;
Console.WriteLine("baseline: recorded max legit delay for test 42");

// Mutant run: the flipped arithmetic inflates the backoff 100000x.
MC.ActiveId = 7;
var t = Stopwatch.StartNew();
var r = await Outcome(() => RetryWithBackoff(guarded, badFactor: 100_000));
Console.WriteLine($"mutant(badFactor=1e5): {r}   [{t.ElapsedMilliseconds}ms wall]");
Console.WriteLine($"  (un-guarded this would await {10 * 100_000}ms = {10 * 100_000 / 1000.0:N0}s per attempt)");

Console.WriteLine();
Console.WriteLine("== (A) deadline checkpoint ==");
MC.ActiveId = 9; MC.Arm(TimeSpan.FromMilliseconds(200));
var t2 = Stopwatch.StartNew();
var r2 = await Outcome(() => Task.Run(() => SpinManySmallSteps(100_000)));   // ~1e11 steps, under any iteration cap
MC.Disarm();
Console.WriteLine($"mutant(spin under iteration budget): {r2}   [{t2.ElapsedMilliseconds}ms wall — vs minutes un-guarded]");

async Task<string> Outcome(Func<Task> body)
{
    try { await body(); return "completed"; }
    catch (MutationTimeoutException e) { return "KILLED (cooperative) — " + e.Message; }
}

// A Polly-like backoff whose delay is computed by mutable arithmetic. The un-mutated
// code asks for ~10ms; a mutant (badFactor) inflates it so the fake clock never reaches
// it -> without a guard the awaiting test hangs. The guard kills it at the request site.
async Task RetryWithBackoff(TimeProvider tp, int badFactor)
{
    for (int attempt = 1; attempt <= 3; attempt++)
    {
        var delay = TimeSpan.FromMilliseconds(10 * attempt * badFactor);   // <- mutation point
        await Task.Delay(delay, tp);
    }
}

// A CPU-bound path under the loop-iteration budget but over a wall-clock deadline.
long SpinManySmallSteps(int millionsOfSteps)
{
    long acc = 0;
    for (int m = 0; m < millionsOfSteps; m++)
        for (int i = 0; i < 1_000_000; i++)
        {
            MC.Checkpoint();          // <- woven at the loop back-edge (LoopStep analog)
            acc += i & 1;
        }
    return acc;
}

// ---- runtime surface (maps onto MutantContext) ---------------------------------
static class MC
{
    public static int ActiveId;
    public static bool Recording;

    // (A) per-mutant wall-clock deadline (monotonic ticks). 0 = disarmed.
    static long _deadline;
    public static void Arm(TimeSpan budget) => _deadline = Stopwatch.GetTimestamp() + (long)(budget.TotalSeconds * Stopwatch.Frequency);
    public static void Disarm() => _deadline = 0;
    // Called from woven checkpoints (LoopStep/GuardStack) — cheap: one compare.
    public static void Checkpoint()
    {
        if (_deadline != 0 && Stopwatch.GetTimestamp() > _deadline)
            throw new MutationTimeoutException("deadline (slow-but-progressing mutant)");
    }

    // (B) baseline-learned time bound. Recording pass captures the longest delay the
    // un-mutated covered code legitimately asks for; mutant runs get k× headroom.
    static readonly Dictionary<int, double> _baselineMaxDelayMs = new();
    static double _runMaxDelayMs;
    public static double BudgetK = 8.0;
    public static double BudgetFloorMs = 50.0;
    public static void OnDelayRequested(int testKey, double ms)
    {
        if (Recording) { _runMaxDelayMs = Math.Max(_runMaxDelayMs, ms); return; }
        var bound = Math.Max(BudgetFloorMs, BudgetK * _baselineMaxDelayMs.GetValueOrDefault(testKey, 0));
        if (ms > bound)
            throw new MutationTimeoutException($"delay {ms:N0}ms > bound {bound:N0}ms (TimeProvider mutant)");
    }
    public static void CommitBaseline(int testKey) { _baselineMaxDelayMs[testKey] = _runMaxDelayMs; _runMaxDelayMs = 0; }
}

sealed class MutationTimeoutException(string why) : Exception($"Mutation killed cooperatively: {why}");

// (B) The guarded provider. TimeProvider.Delay(...) routes through CreateTimer, so one
// override intercepts Delay, CreateTimer, and Task.Delay(timeProvider) alike.
sealed class GuardedTimeProvider(TimeProvider inner, int testKey) : TimeProvider
{
    public override ITimer CreateTimer(TimerCallback cb, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime > TimeSpan.Zero) MC.OnDelayRequested(testKey, dueTime.TotalMilliseconds);
        return inner.CreateTimer(cb, state, dueTime, period);
    }
    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
    public override long GetTimestamp() => inner.GetTimestamp();
    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;
    public override long TimestampFrequency => inner.TimestampFrequency;
}
