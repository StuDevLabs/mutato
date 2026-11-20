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
}
