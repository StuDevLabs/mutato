using System.Diagnostics;
using System.Reflection;

namespace Rewriter.Tests;

/// <summary>
/// E537 prototype: the await guard (src/Mutato.CscWrapper/AwaitGuard.cs). Every wait on a task in
/// target code goes through <c>MutantContext.Guard</c>, which is inert unless a mutant is active
/// and a deadline armed, and otherwise unwinds a wait the mutant never completes with
/// MutationTimeoutException once the deadline fires. Pinned: the shapes it wraps, that it adds no
/// mutant, that every shape compiles, that it is inert with no mutant, and that it unblocks both
/// an await and a sync wait on a task nothing completes.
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
        string[] wrapped = ["AwaitTask", "AwaitConfigured", "AwaitValueTask", "AwaitPlain", "SyncResult",
            "SyncGetResult", "SyncWait"];
        foreach (var m in wrapped)
        {
            var at = text.IndexOf($" {m}(bool add)", StringComparison.Ordinal);
            var end = text.IndexOf("public static", at, StringComparison.Ordinal);
            await Assert.That(text[at..end]).Contains("MutantContext.Guard(").Because(m);
        }
        await Assert.That(text).DoesNotContain("Guard(Task.Yield())");
        await Assert.That(text).Contains("nameof(Never.Task.Result)");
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
}
