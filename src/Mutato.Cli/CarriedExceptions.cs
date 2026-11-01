using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Mutato.Cli;

/// <summary>
/// Warm-lane contamination by a CACHED EXCEPTION: proof, not inference, that a mutant's run
/// failed on state an earlier mutant left behind.
/// <para>
/// A warm lane drains many mutants in one process. Code that memoises a failure keeps the
/// exception OBJECT and rethrows that same instance on every later access: <c>Lazy&lt;T&gt;</c> in
/// its default mode, a faulted <c>Task</c> that is awaited again, a static cache of results. So
/// once one mutant genuinely breaks such a factory (a real kill), every later mutant in the
/// lane that touches it fails with the first mutant's exception, mutated or not. On
/// ChebyshevSharp one <c>static Lazy&lt;Report&gt;</c> turned a handful of real kills into 269
/// kills carrying the same message, and ground truth found most of them false.
/// </para>
/// <para>
/// The worker sees every throw and rethrow through <see cref="AppDomain.FirstChanceException"/>,
/// which reports the exception object itself. Each object is tagged, the first time it is
/// thrown, with the run it was thrown in. A later throw of a tagged object during a DIFFERENT run
/// means that run observed a failure that was created before it began. Runs are compared rather
/// than mutant ids because a mutant can run twice in one worker: a timeout requeued onto the same
/// lane would otherwise confirm itself by rethrowing the timeout its first attempt cached.
/// The orchestrator then re-decides the mutant in a fresh worker, where the mutant is the first
/// toucher and the failure, if it recurs, is its own. False positives cost one respawn and one
/// rerun, never a verdict: the fresh worker's reading is the one that counts.
/// </para>
/// <para>
/// Exceptions first thrown OUTSIDE a run (the coverage pass, worker start-up) are tagged with
/// <see cref="Outside"/> and never reported. A warm lane does not run the coverage pass, and a
/// failure cached by unmutated code is the suite's own behaviour, not a carried verdict.
/// </para>
/// </summary>
internal static class CarriedExceptions
{
    private sealed record Run(int MutantId);

    private static readonly Run Outside = new(0);
    private static readonly ConditionalWeakTable<Exception, Run> origin = new();
    private static Run currentRun = Outside;
    private static int carriedFrom;
    private static int installed;

    public static void Install()
    {
        if (Interlocked.Exchange(ref installed, 1) == 0)
        {
            AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
        }
    }

    /// <summary>Open a mutant's observation window and clear the previous run's finding.</summary>
    public static void BeginRun(int mutantId)
    {
        Volatile.Write(ref carriedFrom, 0);
        Volatile.Write(ref currentRun, new Run(mutantId));
    }

    /// <summary>Close the window. Returns the id of the mutant whose earlier run first threw an
    /// exception that was thrown again in this run (the same mutant's, for a retry), or 0 when
    /// nothing carried over.</summary>
    public static int EndRun()
    {
        Volatile.Write(ref currentRun, Outside);
        return Volatile.Read(ref carriedFrom);
    }

    // Runs inside user code on every throw: it must never throw and must stay cheap. The table
    // lookup is a weak-keyed hash probe, so even a suite that throws thousands of exceptions
    // pays microseconds.
    private static void OnFirstChance(object? sender, FirstChanceExceptionEventArgs e)
    {
        try
        {
            var current = Volatile.Read(ref currentRun);
            var ex = e.Exception;
            if (origin.TryGetValue(ex, out var first))
            {
                if (!ReferenceEquals(current, Outside) && !ReferenceEquals(first, Outside)
                    && !ReferenceEquals(first, current))
                {
                    Interlocked.CompareExchange(ref carriedFrom, first.MutantId, 0);
                }

                return;
            }

            origin.AddOrUpdate(ex, current);
        }
        catch { }
    }
}
