namespace Mutato;

/// <summary>
/// The user-facing surface of the OPTIONAL mutation-testing hook library. Reference
/// <c>Mutato.Testing</c> from a test project and use these to write cooperative hooks
/// that turn otherwise slow / deadlocking mutants into fast, in-process kills. Every
/// member is inert under a normal test run (no mutation host, nothing armed), so the
/// reference is safe to keep permanently.
///
/// The intended pattern: the mutation engine cannot see your test's synchronization
/// (fake clocks, pollers, queues) — but YOU can. Two complementary hooks:
/// <list type="bullet">
/// <item><see cref="CancellationToken"/> — flow it into your test helpers' waits
/// (or link it with your framework's token); a mutant that stalls a wait is cancelled
/// at the engine's per-mutant deadline instead of hanging to the outer timeout.</item>
/// <item><see cref="DeclareOperationSize"/> — declare the size of an operation the
/// code under test is about to perform, at the request site; a mutant that inflates
/// it beyond the test's baseline envelope dies BEFORE the wait ever starts — the one
/// kill a cancellation token cannot make. A ready-made TimeProvider adapter is
/// <see cref="MutationTimeGuard.Wrap"/>.</item>
/// </list>
/// </summary>
public static class MutationTesting
{
    /// <summary>
    /// True when this process is orchestrated by the mutation runner — the warm workers
    /// set it at startup, and the cold (fresh-process) runner is detected via its
    /// <c>MUTANT_ACTIVE_ID</c> environment variable. Use it to gate hooks that should
    /// not run under a normal <c>dotnet test</c>.
    /// </summary>
    public static bool IsRunning =>
        MutantContext.HostActive || Environment.GetEnvironmentVariable("MUTANT_ACTIVE_ID") is not null;

    /// <summary>The mutant currently switched on; 0 during baseline/coverage passes.</summary>
    public static int ActiveMutantId => MutantContext.ActiveId;

    /// <summary>True while a mutant (not original behaviour) is running.</summary>
    public static bool IsMutantActive => MutantContext.ActiveId != 0;

    /// <summary>
    /// Declare the size of an operation the code under test is about to perform — a
    /// delay length in ms, a retry count, a queue depth; the engine does not care what
    /// it measures. During the baseline pass the engine learns each test's operating
    /// envelope (its largest legitimate declaration); during a mutant run a declaration
    /// far outside that envelope throws a catchable <see cref="MutationEnvelopeException"/>,
    /// killing the mutant AT THE REQUEST — before it ever starts an uncancellable wait.
    /// No-op when nothing is armed (normal runs, or no baseline learned).
    /// </summary>
    public static void DeclareOperationSize(double size) => MutantContext.DeclareOperationSize(size);

    /// <summary>
    /// Cancelled when the engine's per-mutant deadline passes. Flow it into the waits of
    /// hand-rolled poll/wait helpers (<c>Task.Delay(…, token)</c>, <c>WaitAsync(token)</c>,
    /// or link it with your test framework's token via
    /// <c>CancellationTokenSource.CreateLinkedTokenSource</c>) so a mutant that stalls the
    /// wait is killed in-process instead of hanging to the orchestrator's hard timeout.
    /// <see cref="System.Threading.CancellationToken.None"/> outside a mutant run, so it
    /// is inert under normal test runs. Read it at point of use — a fresh deadline is
    /// armed per mutant; never cache it across tests.
    /// </summary>
    public static CancellationToken CancellationToken => MutantContext.DeadlineToken;
}
