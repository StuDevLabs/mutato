using System.Diagnostics;
using System.Reflection;
using Microsoft.CodeAnalysis.CSharp;

namespace Rewriter.Tests;

/// <summary>
/// The await guard (src/Mutato.CscWrapper/AwaitGuard.cs). Every wait on a task in
/// target code goes through <c>MutantContext.Guard</c>, which is inert unless a mutant is active
/// and a deadline armed, and otherwise unwinds a wait the mutant never completes with
/// MutationTimeoutException once the deadline fires. Pinned: the shapes it wraps, that it adds no
/// mutant, that every shape compiles, that it is inert with no mutant, that it unblocks both
/// an await and a sync wait on a task nothing completes, that it survives into mutant arms,
/// and that its gate and a target's TFM symbols decide what it wraps. The shapes it must
/// leave compiling are rows in HostileShapesTests.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class AwaitGuardTests
{
    private const string Source = """
        namespace Probe;

        public static class Api
        {
            public static TaskCompletionSource<int> Never = new();

            public static async Task<int> AwaitTask(bool add) => await Never.Task + (add ? 1 : 0);

            public static async Task AwaitConfigured(bool add)
            {
                await Never.Task.ConfigureAwait(false);
                if (add) { }
            }

            public static async Task AwaitParenConfigured(bool add)
            {
                await (Never.Task.ConfigureAwait(false));
                if (add) { }
            }

            public static async ValueTask<int> AwaitValueTask(bool add) =>
                await new ValueTask<int>(Never.Task).ConfigureAwait(false) + (add ? 1 : 0);

            public static async Task AwaitPlain(bool add)
            {
                await Task.Yield();
                await (add ? Task.CompletedTask : Never.Task);
            }

            public static int SyncResult(bool add) => Never.Task.Result + (add ? 1 : 0);

            public static int SyncGetResult(bool add) => Never.Task.GetAwaiter().GetResult() + (add ? 1 : 0);

            public static void SyncWait(bool add)
            {
                ((Task)Never.Task).Wait();
                if (add) { }
            }

            public static string NotATask() => nameof(Never.Task.Result);
        }
        """;

    [Test]
    public async Task Wraps_every_task_wait_and_adds_no_mutant()
    {
        var on = Snippets.Rewrite(Source);
        // Not a mutation: the catalog is what it would be with no guard.
        await Assert.That(on.Catalog.Any(m => m.Replacement.Contains("Guard"))).IsFalse();
        await Snippets.AssertMutatedCompiles(on);
        var text = on.Mutated.SyntaxTrees.First(t => t.FilePath.EndsWith("Snippet.cs")).ToString();
        // Schemata copy an operand into each arm, so count methods, not calls. Task.Yield is a
        // YieldAwaitable and stays bare; nameof is untouched.
        string[] wrapped = ["AwaitTask", "AwaitConfigured", "AwaitParenConfigured", "AwaitValueTask", "AwaitPlain", "SyncResult",
            "SyncGetResult", "SyncWait"];
        foreach (var m in wrapped)
        {
            var at = text.IndexOf($" {m}(bool add)", StringComparison.Ordinal);
            var end = text.IndexOf("public static", at, StringComparison.Ordinal);
            await Assert.That(HasAwaitGuard(text[at..end])).IsTrue().Because(m);
        }
        await Assert.That(text).DoesNotContain("Guard(Task.Yield())");
        await Assert.That(text).Contains("nameof(Never.Task.Result)");
    }

    private static string Woven(Rewritten r) =>
        r.Mutated.SyntaxTrees.First(t => t.FilePath.EndsWith("Snippet.cs")).ToString();

    // Guard( or GuardSync(, not the recursion guard's GuardStack().
    private static bool HasAwaitGuard(string text) =>
        text.Contains("MutantContext.Guard(") || text.Contains("MutantContext.GuardSync(");

    [Test]
    public async Task Off_wraps_nothing()
    {
        var off = Snippets.Rewrite(Source, awaitGuard: false);
        var on = Snippets.Rewrite(Source);
        await Snippets.AssertMutatedCompiles(off);
        await Assert.That(HasAwaitGuard(Woven(off))).IsFalse();
        // The mutant set doesn't move with the gate: same ids, same replacements.
        await Assert.That(off.Catalog.Select(m => (m.Id, m.Replacement))
            .SequenceEqual(on.Catalog.Select(m => (m.Id, m.Replacement)))).IsTrue();
    }

    private const string Untouched = """
        namespace Probe;

        public static class Api
        {
            public static async Task<int> Each(IAsyncEnumerable<int> xs, IAsyncDisposable d)
            {
                var sum = 0;
                await foreach (var x in xs.ConfigureAwait(false)) sum += x;
                await using (d.ConfigureAwait(false)) { }
                await using var held = d;
                return sum + 1;
            }

            public static async Task<object> Dyn(dynamic d, bool add) => await d + (add ? 1 : 0);

            public static async Task<int> Generic<T>(T t, bool add) where T : Task<int> => await t + (add ? 1 : 0);

            public static async Task Yielded(bool add)
            {
                await Task.Yield();
                if (add) { }
            }

            public static string Named(Task<int> t) => nameof(t.Result) + nameof(Task<int>.Result);

            public sealed class Holder { public Task<int> Pending = Task.FromResult(1); }

            public static int? Conditional(Task<int>? t, Holder? h, bool add)
            {
                t?.Wait();
                h?.Pending.Wait();
                _ = h?.Pending.GetAwaiter().GetResult();
                return t?.Result + h?.Pending.Result + (add ? 1 : 0);
            }

            public static System.Linq.Expressions.Expression<Func<Task<int>, int>> Tree(bool add) =>
                x => x.Result + (add ? 1 : 0);
        }
        """;

    // What the guard can't reach without changing what the code does, or has no task to wrap.
    [Test]
    public async Task Leaves_compiler_made_awaits_and_non_task_operands_alone()
    {
        var r = Snippets.Rewrite(Untouched);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog).IsNotEmpty();
        await Assert.That(HasAwaitGuard(Woven(r))).IsFalse().Because(Woven(r));
    }

    // A mutant's arm keeps only the original branch of the schemata nested in it, and must
    // keep the guard, which is not a schema. Every operator mutant here awaits t first, so with t
    // never completing each must unwind when the deadline fires. (The `return 0` mutant drops
    // the await along with the rest of the expression.)
    [Test]
    public async Task A_guarded_await_inside_a_mutated_operand_is_guarded_in_every_arm()
    {
        const string source = """
            namespace Probe;

            public static class Api
            {
                public static TaskCompletionSource<int> Never = new();

                public static async Task<int> Mixed(int a) => await Never.Task + a * 2 - (a > 1 ? 3 : 4);
            }
            """;
        var r = Snippets.Rewrite(source);
        await Snippets.AssertMutatedCompiles(r);
        var text = Woven(r);
        // An await per arm of the outer operator, each on the guard.
        var awaits = text.Split("await ").Length - 1;
        var guarded = text.Split("await global::Mutato.MutantContext.Guard(").Length - 1;
        await Assert.That(awaits).IsGreaterThan(1);
        await Assert.That(guarded).IsEqualTo(awaits).Because(text);

        var asm = r.LoadMutated();
        var operators = r.Catalog.Where(m => m.Category != "Return").ToList();
        await Assert.That(operators.Count).IsGreaterThanOrEqualTo(4);
        foreach (var m in operators)
        {
            Exception? thrown = null;
            var sw = Stopwatch.StartNew();
            Mutato.MutantContext.ActiveId = m.Id;
            Mutato.MutantContext.ArmDeadline(100);
            try
            {
                await (Task<int>)Snippets.Call(asm, "Probe.Api", "Mixed", 2)!;
            }
            catch (Exception e)
            {
                thrown = e;
            }
            finally
            {
                Mutato.MutantContext.DisarmDeadline();
                Mutato.MutantContext.ActiveId = 0;
            }

            await Assert.That(thrown?.GetType().Name).IsEqualTo("MutationTimeoutException")
                .Because(
                    $"mutant {m.Id} {m.Category} {m.Symbol} col {m.StartColumn}-{m.EndColumn} ({m.Replacement}): {thrown}");
            await Assert.That(sw.ElapsedMilliseconds).IsLessThan(5000);
        }
    }

    private const string ValueTaskSource = """
        using System;
        using System.Threading.Tasks;

        namespace Probe
        {
            public static class Api
            {
                public static async Task<int> Both(Task<int> t, ValueTask<int> v, bool add) =>
                    await t + await v.ConfigureAwait(false) + (add ? 1 : 0);
            }
        }
        """;

    // The injected runtime declares its ValueTask overloads only under the TFM symbols that
    // say the BCL has ValueTask (netcoreapp2.1+, netstandard2.1+), and the weaver wraps a
    // ValueTask only under the same symbols. A netstandard2.0 or net4x target defines
    // neither: its ValueTask (from System.Threading.Tasks.Extensions) stays bare, its Task
    // is still guarded, and the woven program compiles against a runtime with no ValueTask
    // overload. C# 10 is the floor the injected runtime already needs (file-scoped namespace).
    [Test]
    [Arguments(new string[0], false)]
    [Arguments(new[] { "NETSTANDARD2_0", "NETSTANDARD" }, false)]
    [Arguments(new[] { "NETFRAMEWORK", "NET462", "NET462_OR_GREATER" }, false)]
    [Arguments(new[] { "NETSTANDARD2_1", "NETSTANDARD2_1_OR_GREATER" }, true)]
    [Arguments(new[] { "NET8_0", "NETCOREAPP2_1_OR_GREATER" }, true)]
    public async Task A_target_without_ValueTask_symbols_guards_only_its_tasks(string[] symbols, bool valueTask)
    {
        var opts = new CSharpParseOptions(LanguageVersion.CSharp10, preprocessorSymbols: symbols);
        var r = Snippets.Rewrite(ValueTaskSource, parseOptions: opts);
        await Snippets.AssertMutatedCompiles(r);
        var text = Woven(r);
        await Assert.That(text).Contains("Guard(t)");
        await Assert.That(text.Contains("Guard(v)")).IsEqualTo(valueTask).Because(text);
    }

    [Test]
    public async Task Inert_with_no_mutant_active()
    {
        var tcs = new TaskCompletionSource<int>();
        Mutato.MutantContext.ArmDeadline(50);
        try
        {
            await Assert.That(ReferenceEquals(Mutato.MutantContext.Guard(tcs.Task), tcs.Task)).IsTrue();
        }
        finally
        {
            Mutato.MutantContext.DisarmDeadline();
        }
        Activation.With(1, () =>
        {
            // active but no deadline armed: still the very task
            if (!ReferenceEquals(Mutato.MutantContext.Guard(tcs.Task), tcs.Task))
            {
                throw new InvalidOperationException("guard wrapped a task with no deadline armed");
            }
            return 0;
        });
    }

    [Test]
    [Arguments("AwaitTask")]
    [Arguments("AwaitConfigured")]
    [Arguments("AwaitParenConfigured")]
    [Arguments("AwaitValueTask")]
    [Arguments("AwaitPlain")]
    [Arguments("SyncResult")]
    [Arguments("SyncGetResult")]
    [Arguments("SyncWait")]
    public async Task Unwinds_a_wait_nothing_completes_when_the_deadline_fires(string method)
    {
        var asm = Snippets.Rewrite(Source).LoadMutated();
        var before = Mutato.MutantContext.GuardFiredCount;
        var sw = Stopwatch.StartNew();
        Exception? thrown = null;
        Mutato.MutantContext.ActiveId = 1;
        Mutato.MutantContext.ArmDeadline(200);
        try
        {
            var r = Snippets.Call(asm, "Probe.Api", method, false);
            if (r is Task t)
            {
                await t;
            }
            else if (r is ValueTask<int> vt)
            {
                await vt;
            }
        }
        catch (Exception e)
        {
            thrown = e is TargetInvocationException { InnerException: { } inner } ? inner : e;
        }
        finally
        {
            Mutato.MutantContext.DisarmDeadline();
            Mutato.MutantContext.ActiveId = 0;
        }

        await Assert.That(sw.ElapsedMilliseconds).IsLessThan(5000);
        var leaf = thrown is AggregateException agg ? agg.InnerException : thrown;
        await Assert.That(leaf?.GetType().Name).IsEqualTo("MutationTimeoutException").Because($"{thrown}");
        await Assert.That(Mutato.MutantContext.GuardFiredCount).IsGreaterThan(before);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_guarded_wait_passes_the_tasks_own_exception_through(bool cancelled)
    {
        // The task completes AFTER the guard took it: the promise copies the outcome.
        var tcs = new TaskCompletionSource<int>();
        Exception thrown = cancelled ? new OperationCanceledException("own", new CancellationToken(true))
            : new InvalidOperationException("own");
        Exception? seen = null;
        Mutato.MutantContext.ActiveId = 1;
        Mutato.MutantContext.ArmDeadline(10_000);
        try
        {
            var guarded = Mutato.MutantContext.Guard(tcs.Task);
            await Assert.That(ReferenceEquals(guarded, tcs.Task)).IsFalse();
            if (cancelled)
            {
                tcs.SetCanceled(((OperationCanceledException)thrown).CancellationToken);
                // A cancelled TCS stores its own exception: read back the very object to compare.
                try
                {
                    await tcs.Task;
                }
                catch (OperationCanceledException e)
                {
                    thrown = e;
                }
            }
            else
            {
                tcs.SetException(thrown);
            }
            try
            {
                await guarded;
            }
            catch (Exception e)
            {
                seen = e;
            }
        }
        finally
        {
            Mutato.MutantContext.DisarmDeadline();
            Mutato.MutantContext.ActiveId = 0;
        }

        if (cancelled)
        {
            // A task cancelled with no stored exception makes a fresh one per await, bare or not:
            // what must match is its type and token.
            await Assert.That(seen?.GetType()).IsEqualTo(thrown.GetType());
            await Assert.That(((OperationCanceledException)seen!).CancellationToken)
                .IsEqualTo(((OperationCanceledException)thrown).CancellationToken);
        }
        else
        {
            await Assert.That(ReferenceEquals(seen, thrown)).IsTrue();
        }
    }

    [Test]
    public async Task An_awaited_operation_cancelled_exception_keeps_its_type()
    {
        // A plain OperationCanceledException thrown by an async method, not a TaskCanceledException.
        var gate = new TaskCompletionSource();

        async Task<int> Throws()
        {
            await gate.Task;
            throw new OperationCanceledException("own");
        }

        Exception? seen = null;
        Mutato.MutantContext.ActiveId = 1;
        Mutato.MutantContext.ArmDeadline(10_000);
        try
        {
            var guarded = Mutato.MutantContext.Guard(Throws());
            gate.SetResult();
            try
            {
                await guarded;
            }
            catch (Exception e)
            {
                seen = e;
            }
        }
        finally
        {
            Mutato.MutantContext.DisarmDeadline();
            Mutato.MutantContext.ActiveId = 0;
        }

        await Assert.That(seen?.GetType()).IsEqualTo(typeof(OperationCanceledException));
        await Assert.That(seen?.Message).IsEqualTo("own");
    }

    // A sync wait blocks on the task itself, so a task queued on the waiter's own exclusive
    // scheduler still runs inline: on a promise it would wait for the thread the waiter holds,
    // until the deadline killed a mutant that did nothing wrong.
    [Test]
    public async Task A_sync_wait_still_runs_a_queued_task_inline()
    {
        var pair = new ConcurrentExclusiveSchedulerPair();
        var before = Mutato.MutantContext.GuardFiredCount;
        // Armed and timed from inside the parent: the waits are the claim. On a busy pool (parallel tests'
        // compiles on a 4-core runner) the parent itself can sit queued for ~1.8 s before it starts.
        var sw = new Stopwatch();
        Mutato.MutantContext.ActiveId = 1;
        try
        {
            var parent = Task.Factory.StartNew(() =>
            {
                Mutato.MutantContext.ArmDeadline(3000);
                sw.Start();
                var child = Task.Factory.StartNew(() => 42, CancellationToken.None, TaskCreationOptions.None,
                    pair.ExclusiveScheduler);
                var sum = Mutato.MutantContext.GuardSync(child).Result
                    + Mutato.MutantContext.GuardSync(Task.Factory.StartNew(() => 1, CancellationToken.None,
                        TaskCreationOptions.None, pair.ExclusiveScheduler)).GetAwaiter().GetResult();
                sw.Stop();
                return sum;
            }, CancellationToken.None, TaskCreationOptions.None, pair.ExclusiveScheduler);
            await Assert.That(await parent).IsEqualTo(43);
        }
        finally
        {
            Mutato.MutantContext.DisarmDeadline();
            Mutato.MutantContext.ActiveId = 0;
        }

        await Assert.That(sw.ElapsedMilliseconds).IsLessThan(2000);
        await Assert.That(Mutato.MutantContext.GuardFiredCount).IsEqualTo(before);
    }

    // `.Wait()` and `.Result` on a task an async method cancelled throw AggregateException over
    // a TaskCanceledException, not the method's own OperationCanceledException; `GetResult`
    // throws the latter. A guarded sync wait must keep each shape.
    [Test]
    [Arguments("Wait")]
    [Arguments("Result")]
    [Arguments("GetResult")]
    public async Task A_guarded_sync_wait_throws_what_the_bare_wait_throws(string wait)
    {
        static async Task<int> Cancels(Task gate)
        {
            await gate;
            throw new OperationCanceledException("own");
        }

        static Exception? Catch(Action a)
        {
            try
            {
                a();
            }
            catch (Exception e)
            {
                return e;
            }

            return null;
        }

        Action<Task<int>> Waiter(bool guarded) => t =>
        {
            var w = guarded ? Mutato.MutantContext.GuardSync(t) : t;
            switch (wait)
            {
                case "Wait":
                    w.Wait();
                    break;
                case "Result":
                    _ = w.Result;
                    break;
                default:
                    w.GetAwaiter().GetResult();
                    break;
            }
        };

        var bareGate = new TaskCompletionSource();
        var bareTask = Cancels(bareGate.Task);
        var bareWait = Task.Run(() => Catch(() => Waiter(false)(bareTask)));
        bareGate.SetResult();
        var bare = await bareWait;

        var gate = new TaskCompletionSource();
        var task = Cancels(gate.Task);
        Mutato.MutantContext.ActiveId = 1;
        Mutato.MutantContext.ArmDeadline(10_000);
        Exception? seen;
        try
        {
            var guardedWait = Task.Run(() => Catch(() => Waiter(true)(task)));
            await Task.Delay(50); // let the guarded wait block first
            gate.SetResult();
            seen = await guardedWait;
        }
        finally
        {
            Mutato.MutantContext.DisarmDeadline();
            Mutato.MutantContext.ActiveId = 0;
        }

        await Assert.That(seen?.GetType()).IsEqualTo(bare?.GetType());
        await Assert.That((seen as AggregateException)?.InnerException?.GetType())
            .IsEqualTo((bare as AggregateException)?.InnerException?.GetType());
    }

    // A guard counts toward the run whose deadline it captured, and only while that deadline is
    // armed: one that fires after its run disarmed still unwinds its chain, but the next run's
    // before/after reading must not see it.
    [Test]
    public async Task A_guard_that_fires_after_its_run_ended_is_not_counted()
    {
        var never = new TaskCompletionSource<int>();
        Mutato.MutantContext.ActiveId = 1;
        Mutato.MutantContext.ArmDeadline(100);
        var guarded = Mutato.MutantContext.Guard(never.Task);
        Mutato.MutantContext.DisarmDeadline();
        Mutato.MutantContext.ActiveId = 0;
        var before = Mutato.MutantContext.GuardFiredCount;

        Exception? thrown = null;
        try
        {
            await guarded.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception e)
        {
            thrown = e;
        }

        await Assert.That(thrown?.GetType().Name).IsEqualTo("MutationTimeoutException");
        await Assert.That(Mutato.MutantContext.GuardFiredCount).IsEqualTo(before);
    }

    // The bail's poison re-arms a deadline that has already fired. A guard parked on it then fires on the pool after the
    // re-arm, and must still count: a test that catches MutationTimeoutException and passes is a timeout only by the
    // count.
    [Test]
    public async Task A_guard_firing_after_the_poison_still_counts()
    {
        var never = new TaskCompletionSource<int>();
        Mutato.MutantContext.ActiveId = 1;
        Mutato.MutantContext.ArmDeadline(10_000);
        var before = Mutato.MutantContext.GuardFiredCount;
        Exception? thrown = null;
        try
        {
            var guarded = Mutato.MutantContext.Guard(never.Task);
            // Held over the firing and the poison: the guard counts under this lock, so it counts after the poison.
            var countLock = Cells()["GuardFired"];
            lock (countLock)
            {
                Mutato.MutantContext.ArmDeadline(1);
                var fired = Mutato.MutantContext.DeadlineToken;
                SpinWait.SpinUntil(() => fired.IsCancellationRequested, 5000);
                Mutato.MutantContext.ArmDeadline(1);
            }

            try
            {
                await guarded.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception e)
            {
                thrown = e;
            }
        }
        finally
        {
            Mutato.MutantContext.DisarmDeadline();
            Mutato.MutantContext.ActiveId = 0;
        }

        await Assert.That(thrown?.GetType().Name).IsEqualTo("MutationTimeoutException").Because($"{thrown}");
        await Assert.That(Mutato.MutantContext.GuardFiredCount).IsEqualTo(before + 1);
    }

    // A checkpoint reads the deadline with no lock, throws once the Stopwatch has passed it, and only then takes the
    // count's lock. What moves the deadline meanwhile decides whether the throw counts: every arm within the run (a case
    // starting or finishing, the bail's poison, a run token's cancel) keeps it counted, whether the arm came in the gap
    // before the source's timer fired (and so keeps the passed deadline) or read the clock a moment before the deadline
    // passed (and so moved it forward); the next run's arm doesn't. Held open here: the deadline is set behind the
    // Stopwatch with the timer 10 s out, and the checkpoint waits on the count's lock while the arm runs.
    [Test]
    [Arguments("re-arm in the gap", 1)]
    [Arguments("re-arm that read the clock before the deadline passed", 1)]
    [Arguments("next run", 0)]
    public async Task A_checkpoint_throw_counts_for_its_own_run_whatever_arm_comes_before_the_count(
        string arm,
        int counted)
    {
        Mutato.MutantContext.ActiveId = 1;
        Mutato.MutantContext.ArmDeadline(10_000);
        var before = Mutato.MutantContext.GuardFiredCount;
        Exception? thrown = null;
        try
        {
            var countLock = Cells()["GuardFired"];
            var deadlineTs = (long[])Cells()["DeadlineTs"];
            var checkpoint = new Thread(() =>
            {
                try
                {
                    Mutato.MutantContext.Checkpoint();
                }
                catch (Exception e)
                {
                    thrown = e;
                }
            });
            lock (countLock)
            {
                deadlineTs[0] = Stopwatch.GetTimestamp() - 1;
                checkpoint.Start();
                SpinWait.SpinUntil(
                    () => (checkpoint.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0,
                    5000);
                switch (arm)
                {
                    case "re-arm in the gap":
                        Mutato.MutantContext.ArmDeadline(10_000);
                        break;
                    case "next run":
                        Mutato.MutantContext.DisarmDeadline();
                        Mutato.MutantContext.ArmDeadline(10_000);
                        break;
                    default:
                        deadlineTs[0] = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10;
                        break;
                }
            }

            checkpoint.Join();
        }
        finally
        {
            Mutato.MutantContext.DisarmDeadline();
            Mutato.MutantContext.ActiveId = 0;
        }

        await Assert.That(thrown?.GetType().Name).IsEqualTo("MutationTimeoutException").Because($"{thrown}");
        await Assert.That(Mutato.MutantContext.GuardFiredCount).IsEqualTo(before + counted);
    }

    // A deadline that fired stays fired for the rest of its run: a later arm within the run (a case starting or
    // finishing) doesn't give the run's tests back a token that hasn't.
    [Test]
    public async Task A_fired_deadline_stays_fired_until_its_run_is_disarmed()
    {
        Mutato.MutantContext.ActiveId = 1;
        try
        {
            Mutato.MutantContext.ArmDeadline(1);
            var fired = Mutato.MutantContext.DeadlineToken;
            await WhenCancelled(fired);
            Mutato.MutantContext.ArmDeadline(10_000);

            await Assert.That(Mutato.MutantContext.DeadlineToken).IsEqualTo(fired);
            await Assert.That(Mutato.MutantContext.Checkpoint).Throws<Mutato.MutationTimeoutException>();
        }
        finally
        {
            Mutato.MutantContext.DisarmDeadline();
            Mutato.MutantContext.ActiveId = 0;
        }

        Mutato.MutantContext.ArmDeadline(10_000);
        try
        {
            await Assert.That(Mutato.MutantContext.DeadlineToken.IsCancellationRequested).IsFalse();
        }
        finally
        {
            Mutato.MutantContext.DisarmDeadline();
        }
    }

    // A guard reads the armed source and then its token, with no lock, on a test's thread or on a flow the last run
    // left behind. A source a re-arm moves off, within the run or for the next one, may still be read and registered
    // on: disposed, its token throws ObjectDisposedException in the target's code, and a registration made as it is
    // disposed mid-cancel is dropped, so the guard never wakes.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_re_arm_leaves_the_source_it_moves_off_usable(bool nextRun)
    {
        Mutato.MutantContext.ActiveId = 1;
        try
        {
            Mutato.MutantContext.ArmDeadline(nextRun ? 10_000 : 1);
            var old = ArmedSource();
            if (nextRun)
            {
                Mutato.MutantContext.DisarmDeadline();
            }
            else
            {
                await WhenCancelled(old.Token);
            }

            Mutato.MutantContext.ArmDeadline(1);

            await Assert.That(() => old.Token).ThrowsNothing();
        }
        finally
        {
            Mutato.MutantContext.DisarmDeadline();
            Mutato.MutantContext.ActiveId = 0;
        }
    }

    private static Dictionary<string, object> Cells() =>
        (Dictionary<string, object>)AppDomain.CurrentDomain.GetData("Mutato.MutantState.v2")!;

    private static CancellationTokenSource ArmedSource() => ((CancellationTokenSource?[])Cells()["DeadlineCts"])[0]!;

    private static Task WhenCancelled(CancellationToken token) =>
        Task.Delay(Timeout.Infinite, token).ContinueWith(
                _ =>
                {
                },
                TaskScheduler.Default)
            .WaitAsync(TimeSpan.FromSeconds(5));

    // A task that completed before the deadline fired keeps its result, even when its
    // forwarding continuation was still queued (RunContinuationsAsynchronously) as the deadline
    // cancelled it.
    [Test]
    public async Task A_task_completed_before_the_deadline_keeps_its_result()
    {
        var before = Mutato.MutantContext.GuardFiredCount;
        for (var i = 0; i < 200; i++)
        {
            var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Mutato.MutantContext.ActiveId = 1;
            Mutato.MutantContext.ArmDeadline(10_000);
            Task<int> guarded;
            try
            {
                guarded = Mutato.MutantContext.Guard(tcs.Task);
                tcs.SetResult(i); // queues the forwarding continuation to the pool
                // ... and the deadline fires before it runs: cancel the armed source right here,
                // as the bail's poison would a moment later.
                var cells = (Dictionary<string, object>)AppDomain.CurrentDomain.GetData("Mutato.MutantState.v2")!;
                ((CancellationTokenSource?[])cells["DeadlineCts"])[0]!.Cancel();
                await Assert.That(await guarded.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(i);
            }
            finally
            {
                Mutato.MutantContext.DisarmDeadline();
                Mutato.MutantContext.ActiveId = 0;
            }
        }

        await Assert.That(Mutato.MutantContext.GuardFiredCount).IsEqualTo(before);
    }
}
