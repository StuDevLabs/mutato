namespace Mutato;

/// <summary>
/// The TimeProvider ADAPTER for the mutation runner's cooperative envelope guard. It is the
/// ONLY component that knows about <see cref="TimeProvider"/>: it translates a delay request
/// into a plain size and declares it via <see cref="MutantContext.DeclareOperationSize"/> — the
/// domain-free extensibility point in the runtime, which knows nothing of time or TimeProvider.
///
/// Route your test's provider through it (see <see cref="MutationTimeGuard"/>) and a mutant
/// that inflates a backoff/timeout is killed at the request site — an in-process, catchable
/// kill — instead of blocking until the runner's outer timeout hard-kills and respawns the
/// worker. One override of <see cref="CreateTimer"/> covers everything: <c>TimeProvider.Delay</c>,
/// <c>Task.Delay(delay, provider)</c>, and <c>ITimer</c> scheduling all route through it. The
/// clock reads (<see cref="GetUtcNow"/> / <see cref="GetTimestamp"/>) delegate unchanged, so
/// fake-clock control in the test is fully preserved.
/// </summary>
public sealed class GuardedTimeProvider : TimeProvider
{
    private readonly TimeProvider _inner;

    public GuardedTimeProvider(TimeProvider inner) => _inner = inner ?? System;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        // dueTime is the time until first fire; Infinite (a disabled/one-shot-armed-later
        // timer) is not a wait to guard. period-only timers likewise start with dueTime.
        // We declare the delay length as a generic size; the runtime decides the verdict.
        if (dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
        {
            MutantContext.DeclareOperationSize(dueTime.TotalMilliseconds);
        }

        return _inner.CreateTimer(callback, state, dueTime, period);
    }

    public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();
    public override long GetTimestamp() => _inner.GetTimestamp();
    public override TimeZoneInfo LocalTimeZone => _inner.LocalTimeZone;
    public override long TimestampFrequency => _inner.TimestampFrequency;
}

/// <summary>Entry point for wiring the cooperative time guard into a test's setup.</summary>
public static class MutationTimeGuard
{
    // One guard per provider INSTANCE. Identity-stable so a test that wraps the same
    // provider at two sites (assign + assert) still sees reference equality — e.g.
    // `builder.TimeProvider = fake; builder.TimeProvider.ShouldBe(fake)` where the
    // auto-wrap rewrites BOTH `fake` upcasts.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TimeProvider, GuardedTimeProvider> _guards = new();

    /// <summary>
    /// Wrap the <see cref="TimeProvider"/> your code under test uses. Register the result
    /// wherever the target resolves its provider, e.g.
    /// <c>services.AddSingleton&lt;TimeProvider&gt;(MutationTimeGuard.Wrap(new FakeTimeProvider()))</c>.
    /// Outside a mutation run (no per-mutant ceiling armed) it is a transparent pass-through.
    /// Idempotent and identity-stable, so the auto-wrap injection can never double-wrap and
    /// wrapping the same provider twice yields the SAME instance.
    /// </summary>
    public static TimeProvider Wrap(TimeProvider inner) =>
        inner is GuardedTimeProvider g ? g : _guards.GetValue(inner, i => new GuardedTimeProvider(i));
}
