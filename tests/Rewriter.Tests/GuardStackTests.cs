using System.Reflection;

namespace Rewriter.Tests;

/// <summary>
/// The recursion guard woven at the entry of every method that holds a mutant
/// (<c>MutantContext.GuardStack</c>). Its stack probe runs on every call, so a mutant that breaks a
/// recursion base case still throws a catchable exception instead of overflowing the stack and killing
/// the warm host. It throws its own MutationStackException, past the runtime's
/// EnsureSufficientExecutionStack line: a library's own stack check fires first in unmutated
/// code, and a mutant that removes that check cannot hide behind an identical exception.
/// Its deadline checkpoint is paced to every 64th call on a thread: a clock read on every call costs
/// tiny hot helpers dearly, and a run past its deadline is still stopped within 64 calls.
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

    // A library with its own stack check, like an expression visitor's.
    private const string Guarded = """
        using System.Runtime.CompilerServices;

        namespace Probe;

        public static class Visitor
        {
            public static int Visit(int n)
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                return n <= 0 ? 0 : 1 + Visit(n - 1);
            }

            public static bool IsSet(int flags) => (flags & 4) != 0;

            // A 40 KB frame: one call steps past the guard's own line (32 KB below the runtime's).
            public static long Wide(int n)
            {
                var frame = default(Frame);
                frame[0] = n;
                RuntimeHelpers.EnsureSufficientExecutionStack();
                return n <= 0 ? 0 : frame[0] + Wide(n - 1);
            }
        }

        [InlineArray(5 * 1024)]
        public struct Frame
        {
            private long _element;
        }
        """;

    // A renderer that tidies up in a finally, as a template renderer releases its scope. The tidy-up holds a
    // mutant of its own, so it is woven too, and during the unwind it runs as deep as the exception was thrown.
    private const string Tidied = """
        using System.Runtime.CompilerServices;

        namespace Probe;

        public static class Renderer
        {
            private static int s_released;

            public static int Render(int n)
            {
                try
                {
                    return Visit(n);
                }
                finally
                {
                    Release(n);
                }
            }

            public static int Visit(int n)
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                return n <= 0 ? 0 : 1 + Visit(n - 1);
            }

            public static void Release(int n)
            {
                if (n > 0)
                {
                    s_released++;
                }
            }
        }
        """;

    private const int OneMegabyte = 1024 * 1024;

    [Test]
    public async Task A_mutant_that_breaks_a_base_case_throws_a_catchable_stack_exception()
    {
        var r = Snippets.Rewrite(Source);
        var asm = r.LoadMutated();
        var unbounded = r.Catalog.Single(m => m.Replacement == "n + 1");

        var thrown = Run(unbounded.Id, () => Snippets.Call(asm, "Probe.Api", "Depth", 10));

        await Assert.That(thrown?.GetType().Name).IsEqualTo("MutationStackException").Because($"{thrown}");
    }

    [Test]
    public async Task A_mutant_that_removes_the_library_s_own_stack_check_throws_the_guard_s_exception()
    {
        var r = Snippets.Rewrite(Guarded);
        var asm = r.LoadMutated();
        var removal = r.In("Visit").Single(m => m.Symbol.Contains("EnsureSufficientExecutionStack"));

        var thrown = OnThread(
            OneMegabyte,
            () => Run(removal.Id, () => Snippets.Call(asm, "Probe.Visitor", "Visit", int.MaxValue)));

        // Not InsufficientExecutionStackException: a test that expects the library's own exception fails.
        await Assert.That(thrown?.GetType().Name).IsEqualTo("MutationStackException").Because($"{thrown}\n{r.Dump()}");
    }

    [Test]
    public async Task A_guarded_call_in_a_finally_during_the_unwind_keeps_the_guard_s_exception()
    {
        var r = Snippets.Rewrite(Tidied);
        var asm = r.LoadMutated();
        var removal = r.In("Visit").Single(m => m.Symbol.Contains("EnsureSufficientExecutionStack"));

        // The finally runs past the guard's line, with no watched step leading there. The runtime's exception thrown
        // from it would replace the guard's, and a test expecting the library's own exception would pass.
        // Then, back above the line, a call on the same thread must find the guard as before.
        var thrown = OnThread(OneMegabyte, () =>
        {
            var deep = Run(removal.Id, () => Snippets.Call(asm, "Probe.Renderer", "Render", int.MaxValue));
            var shallow = Run(removal.Id, () => Snippets.Call(asm, "Probe.Renderer", "Render", 10));
            return shallow is null ? deep : new Exception($"deep {deep}, shallow {shallow}");
        });

        await Assert.That(thrown?.GetType().Name).IsEqualTo("MutationStackException").Because($"{thrown}\n{r.Dump()}");
    }

    [Test]
    public async Task The_next_mutant_on_the_thread_is_not_held_to_an_earlier_mutant_s_unwind()
    {
        var r = Snippets.Rewrite(Tidied);
        var asm = r.LoadMutated();
        var removal = r.In("Visit").Single(m => m.Symbol.Contains("EnsureSufficientExecutionStack"));
        var unrelated = r.In("Release").First();

        // The removal's unwind ends with no guarded call back above the line, so the thread still holds it when the
        // next mutant's first guarded call arrives past the guard's line through unwoven frames. That call gets the
        // runtime's exception, as it did before the unwind was tracked: the guard didn't watch this descent.
        var thrown = OnThread(OneMegabyte, () =>
        {
            var deep = Run(removal.Id, () => Snippets.Call(asm, "Probe.Renderer", "Visit", int.MaxValue));
            var next = Run(unrelated.Id, () => DescendThen(() => PastTheGuardsLine(
                () => Snippets.Call(asm, "Probe.Renderer", "Release", 1))));
            return deep?.GetType().Name == "MutationStackException" ? next : new Exception($"deep {deep}");
        });

        await Assert.That(thrown?.GetType().Name).IsEqualTo(nameof(InsufficientExecutionStackException))
            .Because($"{thrown}");
    }

    [Test]
    public async Task The_next_test_under_the_same_mutant_is_not_held_to_an_earlier_test_s_unwind()
    {
        var r = Snippets.Rewrite(Tidied);
        var asm = r.LoadMutated();
        var removal = r.In("Visit").Single(m => m.Symbol.Contains("EnsureSufficientExecutionStack"));

        // A host that runs several cases under one mutant and names each through CurrentTest (TUnit's direct host):
        // the second case's first guarded call arrives past the guard's line through unwoven frames, on the thread the
        // first case's unwind ended on. It wasn't the case the guard judged, so it meets the guard as before.
        var thrown = OnThread(OneMegabyte, () =>
        {
            try
            {
                Mutato.MutantContext.CurrentTest.Value = "case-1";
                var deep = Run(removal.Id, () => Snippets.Call(asm, "Probe.Renderer", "Visit", int.MaxValue));
                Mutato.MutantContext.CurrentTest.Value = "case-2";
                var next = Run(removal.Id, () => DescendThen(() => PastTheGuardsLine(
                    () => Snippets.Call(asm, "Probe.Renderer", "Release", 1))));
                return deep?.GetType().Name == "MutationStackException" ? next : new Exception($"deep {deep}");
            }
            finally
            {
                Mutato.MutantContext.CurrentTest.Value = null;
            }
        });

        await Assert.That(thrown?.GetType().Name).IsEqualTo(nameof(InsufficientExecutionStackException))
            .Because($"{thrown}");
    }

    [Test]
    public async Task With_an_unrelated_mutant_active_a_guarded_call_in_a_finally_keeps_the_library_s_exception()
    {
        var r = Snippets.Rewrite(Tidied);
        var asm = r.LoadMutated();
        var unrelated = r.In("Release").First();

        // The library's own check throws at the runtime's line, and the guard never threw: the tidy-up's guard, run
        // in the finally a little below the line, must leave the library's exception alone.
        var thrown = OnThread(
            OneMegabyte,
            () => Run(unrelated.Id, () => Snippets.Call(asm, "Probe.Renderer", "Render", int.MaxValue)));

        await Assert.That(thrown?.GetType().Name).IsEqualTo(nameof(InsufficientExecutionStackException))
            .Because($"{thrown}");
    }

    [Test]
    [Arguments(256 * 1024)]
    [Arguments(512 * 1024)]
    [Arguments(OneMegabyte)]
    public async Task With_an_unrelated_mutant_active_the_library_s_own_check_fires_first(int stackSize)
    {
        var r = Snippets.Rewrite(Guarded);
        var asm = r.LoadMutated();
        var unrelated = r.In("IsSet").First();

        // Twice on the same thread: the second descent runs on a calibrated guard.
        var thrown = OnThread(stackSize, () =>
        {
            var first = Run(unrelated.Id, () => Snippets.Call(asm, "Probe.Visitor", "Visit", int.MaxValue));
            var second = Run(unrelated.Id, () => Snippets.Call(asm, "Probe.Visitor", "Visit", int.MaxValue));
            return first?.GetType() == second?.GetType() ? second : new Exception($"first {first}, second {second}");
        });

        await Assert.That(thrown?.GetType().Name).IsEqualTo(nameof(InsufficientExecutionStackException))
            .Because($"{thrown}");
    }

    [Test]
    public async Task On_a_thread_that_found_the_runtime_s_line_one_wide_step_still_meets_the_library_s_check()
    {
        var r = Snippets.Rewrite(Guarded);
        var asm = r.LoadMutated();
        var unrelated = r.In("IsSet").First();

        // The narrow descent finds the runtime's line; the wide one then crosses the guard's in one step,
        // without the guard having seen the band between, where the library's own check would have fired.
        var thrown = OnThread(OneMegabyte, () =>
        {
            var narrow = Run(unrelated.Id, () => Snippets.Call(asm, "Probe.Visitor", "Visit", int.MaxValue));
            var wide = Run(unrelated.Id, () => Snippets.Call(asm, "Probe.Visitor", "Wide", int.MaxValue));
            return narrow is InsufficientExecutionStackException ? wide : new Exception($"narrow {narrow}");
        });

        await Assert.That(thrown?.GetType().Name).IsEqualTo(nameof(InsufficientExecutionStackException))
            .Because($"{thrown}");
    }

    [Test]
    public async Task A_call_caught_past_the_guard_s_line_does_not_count_as_a_step_through_the_band()
    {
        var r = Snippets.Rewrite(Guarded);
        var asm = r.LoadMutated();
        var unrelated = r.In("IsSet").First();

        // The narrow descent finds the runtime's line. Unwoven frames then go past the guard's own line,
        // where the first guarded call gets the runtime's exception; caught there, the next guarded call
        // is the very next one on the thread, a step of nothing, but from a position below the band.
        var thrown = OnThread(OneMegabyte, () =>
        {
            var narrow = Run(unrelated.Id, () => Snippets.Call(asm, "Probe.Visitor", "Visit", int.MaxValue));
            Exception? first = null, second = null;
            Run(unrelated.Id, () => DescendThen(() => PastTheGuardsLine(() =>
            {
                first = Run(unrelated.Id, () => Snippets.Call(asm, "Probe.Visitor", "Visit", 0));
                second = Run(unrelated.Id, () => Snippets.Call(asm, "Probe.Visitor", "Visit", 0));
            })));
            return narrow is InsufficientExecutionStackException && first is InsufficientExecutionStackException
                ? second
                : new Exception($"narrow {narrow}, first {first}");
        });

        await Assert.That(thrown?.GetType().Name).IsEqualTo(nameof(InsufficientExecutionStackException))
            .Because($"{thrown}");
    }

    [Test]
    [Arguments(160 * 1024)]
    [Arguments(256 * 1024)]
    [Arguments(512 * 1024)]
    [Arguments(OneMegabyte)]
    [Arguments(8 * OneMegabyte)]
    public async Task Unbounded_recursion_is_caught_on_any_stack_size(int stackSize)
    {
        var r = Snippets.Rewrite(Source);
        var asm = r.LoadMutated();
        var unbounded = r.Catalog.Single(m => m.Replacement == "n + 1");

        var thrown = OnThread(stackSize, () => Run(unbounded.Id, () => Snippets.Call(asm, "Probe.Api", "Depth", 10)));

        // A stack too small to be sure of the runtime's full reserve keeps the runtime's exception (and
        // an OS may round a small stack up).
        string[] expected = stackSize < 256 * 1024
            ? ["MutationStackException", nameof(InsufficientExecutionStackException)]
            : ["MutationStackException"];
        await Assert.That(thrown?.GetType().Name).IsIn(expected).Because($"{thrown}");
    }

    [Test]
    public async Task Unbounded_recursion_is_caught_on_a_pool_thread()
    {
        var r = Snippets.Rewrite(Source);
        var asm = r.LoadMutated();
        var unbounded = r.Catalog.Single(m => m.Replacement == "n + 1");

        var thrown = await Task.Run(() => Run(unbounded.Id, () => Snippets.Call(asm, "Probe.Api", "Depth", 10)));

        await Assert.That(thrown?.GetType().Name).IsEqualTo("MutationStackException").Because($"{thrown}");
    }

    [Test]
    public async Task A_thread_that_first_reaches_the_guard_already_past_the_runtime_s_line_keeps_the_runtime_s_exception()
    {
        var r = Snippets.Rewrite(Source);
        var asm = r.LoadMutated();
        var unbounded = r.Catalog.Single(m => m.Replacement == "n + 1");

        // Unwoven frames take the thread past EnsureSufficientExecutionStack's line before the first
        // guarded call, so the guard cannot tell how much stack is left and must not go deeper.
        var thrown = OnThread(
            OneMegabyte,
            () => Run(unbounded.Id, () => DescendThen(() => Snippets.Call(asm, "Probe.Api", "Depth", 10))));

        await Assert.That(thrown?.GetType().Name).IsEqualTo(nameof(InsufficientExecutionStackException))
            .Because($"{thrown}");
    }

    // On a small stack ordinary code runs past the runtime's line (at half of a stack no larger than the reserve), so
    // the runtime's check failing there says nothing about the mutant, whether or not the thread made a guarded call
    // above the line first.
    [Test]
    [MatrixDataSource]
    public async Task On_a_small_stack_calls_past_the_runtime_s_line_run_with_an_unrelated_mutant_active(
        [Matrix(64 * 1024, 65 * 1024, 96 * 1024, 128 * 1024)] int stackSize, [Matrix(true, false)] bool guardedFirst)
    {
        var r = Snippets.Rewrite(Source);
        var asm = r.LoadMutated();
        var unrelated = r.In("IsSet").First();
        var depth = asm.GetType("Probe.Api")!.GetMethod("Depth")!.CreateDelegate<Func<int, int>>();

        var result = 0;

        Exception? Descend() => Run(unrelated.Id, () =>
        {
            if (guardedFirst)
            {
                depth(0);
            }

            DescendThen(() => result = depth(5));
        });

        // Compiled on a roomy stack first: the JIT needs more than these threads have.
        OnThread(OneMegabyte, Descend);
        result = 0;
        // An ended thread's stack goes to the next thread that fits it, as other tests' stacks do here.
        OnThread(256 * 1024, () => null);
        var thrown = OnSmallStack(stackSize, Descend);

        await Assert.That(thrown).IsNull().Because($"{thrown}");
        await Assert.That(result).IsEqualTo(5);
    }

    [Test]
    public async Task Without_the_TFM_s_Unsafe_the_guard_binds_it_at_run_time()
    {
        // netstandard2.0 and .NET Framework targets: no NET5_0_OR_GREATER at compile time, so the probe
        // binds Unsafe.ByteOffset by reflection.
        var r = Snippets.Rewrite(
            Source,
            parseOptions: Snippets.ParseOpts.WithPreprocessorSymbols(Array.Empty<string>()));
        var asm = r.LoadMutated();
        var unbounded = r.Catalog.Single(m => m.Replacement == "n + 1");

        var thrown = OnThread(OneMegabyte, () => Run(unbounded.Id, () => Snippets.Call(asm, "Probe.Api", "Depth", 10)));

        await Assert.That(thrown?.GetType().Name).IsEqualTo("MutationStackException").Because($"{thrown}");
    }

    private static void DescendThen(Action body)
    {
        if (System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            DescendThen(body);
            return;
        }

        body();
    }

    // 40 KB below the runtime's line: past the guard's, a quarter of the 128 KB reserve below it.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void PastTheGuardsLine(Action body)
    {
        Span<byte> frame = stackalloc byte[40 * 1024];
        frame[^1] = 1;
        body();
        GC.KeepAlive(frame[0]);
    }

    // glibc gives a new thread the stack of an ended one, up to four times the size asked for. On such a thread the
    // runtime's line is far from the top, so this one keeps that stack in use and the next thread gets another.
    private static Exception? OnSmallStack(int stackSize, Func<Exception?> body) => OnThread(stackSize, () =>
    {
        var top = StackPosition();
        long line = 0;
        DescendThen(() => line = StackPosition());
        return top - line <= 72 * 1024 ? body() : OnSmallStack(stackSize, body);
    });

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static long StackPosition()
    {
        byte here = 0;
        return System.Runtime.CompilerServices.Unsafe.ByteOffset(
            ref System.Runtime.CompilerServices.Unsafe.NullRef<byte>(), ref here);
    }

    private static Exception? OnThread(int stackSize, Func<Exception?> body)
    {
        Exception? result = null;
        var thread = new Thread(() => result = body(), stackSize);
        thread.Start();
        thread.Join();
        return result;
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
        catch (Exception e)
        {
            return e;
        }
        finally
        {
            Mutato.MutantContext.ActiveId = 0;
        }
    }
}
