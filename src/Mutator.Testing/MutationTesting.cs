namespace Mutator;

/// <summary>
/// The user-facing surface of the OPTIONAL mutation-testing hook library. Reference
/// <c>Mutator.Testing</c> from a test project and use these to write cooperative hooks
/// that turn otherwise slow / deadlocking mutants into fast, in-process kills. Every
/// member is inert under a normal test run (no mutation host, nothing armed), so the
/// reference is safe to keep permanently.
///
/// The intended pattern: the mutation engine cannot see your test's synchronization
/// (fake clocks, pollers, queues) — but YOU can. Write a small adapter where your test
/// already controls time or waiting, and have it call <see cref="Report"/> (size-of-work
/// guard) or <see cref="Checkpoint"/> (wall-clock guard) at the request site. E.g. a
/// <c>FakeTimeProvider</c> subclass that reports each timer's due time: a mutant that
/// inflates a delay then dies at the request — catchable, no hang, no worker respawn.
/// A ready-made TimeProvider adapter is <see cref="MutationTimeGuard.Wrap"/>.
/// </summary>
public static class MutationTesting
{
    /// <summary>
    /// True when this process is orchestrated by the mutation runner — the warm workers
    /// set it at startup, and the cold (fresh-process) runner is detected via its
    /// <c>MUTANT_ACTIVE_ID</c> environment variable. Use it to gate hooks that should
    /// not run under a normal <c>dotnet test</c>.
    /// </summary>
    public static bool IsActive =>
        MutantContext.HostActive || Environment.GetEnvironmentVariable("MUTANT_ACTIVE_ID") is not null;

    /// <summary>The mutant currently switched on; 0 during baseline/coverage passes.</summary>
    public static int ActiveMutantId => MutantContext.ActiveId;

    /// <summary>True while a mutant (not original behaviour) is running.</summary>
    public static bool IsMutantActive => MutantContext.ActiveId != 0;

    /// <summary>
    /// Report the magnitude of an operation the code under test is about to perform —
    /// a delay length in ms, a retry count, a queue depth; the engine does not care
    /// what it measures. During the baseline pass the engine learns each test's largest
    /// legitimate magnitude; during a mutant run a report exceeding the armed per-mutant
    /// ceiling throws a catchable <see cref="MutationBudgetException"/>, killing the
    /// mutant AT THE REQUEST — before it ever starts an uncancellable wait. No-op when
    /// nothing is armed (normal runs, or no baseline learned).
    /// </summary>
    public static void Report(double magnitude) => MutantContext.Report(magnitude);

    /// <summary>
    /// Wall-clock checkpoint for hand-rolled wait/poll loops in test helpers. Throws a
    /// catchable <see cref="MutationTimeoutException"/> once the engine's per-mutant
    /// deadline has passed, so a mutant that stalls your polling loop is killed in-process
    /// instead of hanging to the orchestrator's hard timeout. No-op when disarmed.
    /// </summary>
    public static void Checkpoint() => MutantContext.Checkpoint();
}
