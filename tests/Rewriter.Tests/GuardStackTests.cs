using System.Reflection;

namespace Rewriter.Tests;

/// <summary>
/// The recursion guard woven at the entry of every method that holds a mutant
/// (<c>MutantContext.GuardStack</c>). Its stack probe runs on every call, so a mutant that breaks a
/// recursion base case still throws a catchable InsufficientExecutionStackException instead of
/// overflowing the stack and killing the warm host. Its deadline checkpoint is paced to every 64th
/// call on a thread (#563): the clock read was most of the cost of tiny hot helpers, and a run past
/// its deadline is still stopped within 64 calls.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class GuardStackTests
{
    private const string Source = """
        namespace Probe;

        public static class Api
        {
            public static int Depth(int n) => n <= 0 ? 0 : 1 + Depth(n - 1);

            public static bool IsSet(int flags) => (flags & 4) != 0;
        }
        """;

    [Test]
    public async Task A_mutant_that_breaks_a_base_case_throws_a_catchable_stack_exception()
    {
        var r = Snippets.Rewrite(Source);
        var asm = r.LoadMutated();
        var unbounded = r.Catalog.Single(m => m.Replacement == "n + 1");

        var thrown = Run(unbounded.Id, () => Snippets.Call(asm, "Probe.Api", "Depth", 10));

        await Assert.That(thrown?.GetType().Name).IsEqualTo(nameof(InsufficientExecutionStackException))
            .Because($"{thrown}");
    }

    [Test]
    public async Task Past_its_deadline_a_hot_helper_throws_on_every_64th_call()
    {
        var r = Snippets.Rewrite(Source);
        var asm = r.LoadMutated();
        var helper = r.Catalog.First(m => m.MethodName == "IsSet");
        var isSet = asm.GetType("Probe.Api", throwOnError: true)!.GetMethod("IsSet")!;

        var timeouts = 0;
        Mutato.MutantContext.ActiveId = helper.Id;
        Mutato.MutantContext.ArmDeadline(1);
        try
        {
            Thread.Sleep(20);
            // The counter is per thread and starts wherever earlier calls left it, so count over a
            // whole number of periods: exactly one checked call in each 64, whatever the phase.
            for (var i = 0; i < 64 * 10; i++)
            {
                try
                {
                    isSet.Invoke(null, [4]);
                }
                catch (TargetInvocationException e) when (e.InnerException?.GetType().Name == "MutationTimeoutException")
                {
                    timeouts++;
                }
            }
        }
        finally
        {
            Mutato.MutantContext.DisarmDeadline();
            Mutato.MutantContext.ActiveId = 0;
        }

        await Assert.That(timeouts).IsEqualTo(10);
    }

    [Test]
    public async Task Each_thread_counts_its_own_guard_calls()
    {
        var r = Snippets.Rewrite(Source);
        var asm = r.LoadMutated();
        var helper = r.Catalog.First(m => m.MethodName == "IsSet");
        var isSet = asm.GetType("Probe.Api", throwOnError: true)!.GetMethod("IsSet")!;

        // Two fresh threads, each starting its count at zero: 32 calls each, then 32 more.
        // With a per-thread count neither throws in its first 32, and each throws on its 64th.
        // A shared count would reach 64 across the two first halves and throw there.
        var halves = new int[2, 2];
        using var meet = new Barrier(2);
        Mutato.MutantContext.ActiveId = helper.Id;
        Mutato.MutantContext.ArmDeadline(1);
        try
        {
            Thread.Sleep(20);
            var threads = Enumerable.Range(0, 2).Select(t => new Thread(() =>
            {
                for (var half = 0; half < 2; half++)
                {
                    for (var i = 0; i < 32; i++)
                    {
                        try
                        {
                            isSet.Invoke(null, [4]);
                        }
                        catch (TargetInvocationException e) when (e.InnerException?.GetType().Name == "MutationTimeoutException")
                        {
                            halves[t, half]++;
                        }
                    }

                    meet.SignalAndWait();
                }
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
        }
        finally
        {
            Mutato.MutantContext.DisarmDeadline();
            Mutato.MutantContext.ActiveId = 0;
        }

        // Timeouts per thread, first half / second half.
        await Assert.That($"{halves[0, 0]}/{halves[0, 1]} {halves[1, 0]}/{halves[1, 1]}").IsEqualTo("0/1 0/1");
    }

    private static Exception? Run(int mutantId, Action body)
    {
        Mutato.MutantContext.ActiveId = mutantId;
        try
        {
            body();
            return null;
        }
        catch (TargetInvocationException e)
        {
            return e.InnerException;
        }
        finally
        {
            Mutato.MutantContext.ActiveId = 0;
        }
    }
}
