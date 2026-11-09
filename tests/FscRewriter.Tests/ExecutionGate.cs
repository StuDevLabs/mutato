using System.Collections.Concurrent;

namespace FscRewriter.Tests;

/// <summary>
/// One test at a time may RUN snippet code; any number may COMPILE it.
///
/// <para><c>MutantContext.ActiveId</c> (and coverage recording) is one process-wide cell that
/// every loaded snippet — mutated or pristine, any test's — reads on each schemata site. So
/// two tests executing snippets at once would see each other's active mutant. What does not
/// touch it is everything before that: the pristine, probe and mutated fsc launches inside
/// <see cref="Snippets.Rewrite"/>, which are nearly all of a test's time. A class-level
/// <c>[NotInParallel]</c> serialised those too and left a 4-core CI runner at one core for
/// three quarters of the suite.</para>
///
/// <para>So the gate is taken lazily, the first time a test loads a snippet assembly or opens
/// an <see cref="Activation"/>, and held until the test ends — not released per call, because
/// a test that runs mutated code with no activation open is asserting on <c>ActiveId == 0</c>
/// and needs that to hold for its whole execution phase. A test that compiles again after
/// running code keeps the gate across the compile; that only costs parallelism.</para>
/// </summary>
internal static class ExecutionGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static readonly ConcurrentDictionary<TestContext, byte> Holders =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>Takes the gate for the current test if it does not hold it already.</summary>
    public static void Enter()
    {
        var test = TestContext.Current
            ?? throw new InvalidOperationException("snippet code may only run inside a test");
        if (Holders.ContainsKey(test))
        {
            return;
        }

        Gate.Wait();
        Holders[test] = 0;
    }

    [AfterEvery(Test)]
    public static void Leave(TestContext test)
    {
        if (!Holders.TryRemove(test, out _))
        {
            return;
        }

        // Whatever the test left behind, the next holder starts from the inert state.
        global::Mutato.MutantContext.ActiveId = 0;
        global::Mutato.MutantContext.Recording = false;
        Gate.Release();
    }
}
