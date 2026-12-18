using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// A call statement made through <c>?.</c> (<c>sink?.Flush();</c>) is removed like the same call
/// made through <c>.</c>: BlockRemoval when it returns void, CallRemoval (gated) when it doesn't,
/// with the same refusals and the same carve-outs read off the call the chain ends in. What is
/// pinned here:
///
/// 1. <b>The rows match the plain call's.</b> Same category, same symbol, one mutant per
///    statement however long the chain.
/// 2. <b>The refusals still hold.</b> Logging, disposal, a declared variable, and a chain that
///    ends in something other than a call emit nothing, compiled rather than argued.
/// 3. <b>Activating it skips the call</b>, and the null path still runs.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class ConditionalCallRemovalTests
{
    private const string Calls = """
        namespace Probe;

        public interface ISink { void Flush(); }

        public sealed class CountingSink : ISink
        {
            public int Flushes;
            public CountingSink? Next;
            public void Flush() => Flushes++;
            public CountingSink? Self() => this;
            public bool TryFlush() { Flushes++; return true; }
        }

        public static class Api
        {
            public static void Finish(ISink? sink)
            {
                sink?.Flush();
            }

            public static void FinishPlain(ISink sink)
            {
                sink.Flush();
            }

            // a member before the call, a call before the `?.`, and an element access
            public static void Through(CountingSink? s, CountingSink?[] all)
            {
                s?.Next.Flush();
                s?.Self()?.Flush();
                all[0]?.Self().Flush();
            }

            // a result the statement discards: CallRemoval's, behind its gate
            public static int Tried(CountingSink? s)
            {
                s?.TryFlush();
                return s?.Flushes ?? -1;
            }

            public static int Run(CountingSink? s)
            {
                Finish(s);
                return s?.Flushes ?? -1;
            }
        }
        """;

    private const string NotRemovable = """
        using Microsoft.Extensions.Logging;

        namespace Probe;

        public sealed class Holder
        {
            public int P;
            public Holder? Next;
            public bool TryGet(out int v) { v = 1; return true; }
        }

        public sealed class Excluded : IDisposable
        {
            private readonly ILogger? _log;
            private IDisposable? _inner;

            public Excluded(ILogger? log) => _log = log;

            // logging and disposal are carved for `.` and `?.` alike
            public void Logged() { _log?.LogInformation("logged"); }

            public void Dispose() { _inner?.Dispose(); }

            // declares a variable: the guard block would shrink its scope (CS0103)
            public int Declared(Holder? h)
            {
                h?.TryGet(out var v);
                return 0;
            }

            // the chain ends in an assignment, not a call
            public void Assigned(Holder? h) { h?.Next?.P = 1; }
        }
        """;

    private static IEnumerable<CatalogMutant> Removals(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category is "BlockRemoval" or "CallRemoval");

    [Test]
    public async Task A_void_call_through_a_null_conditional_is_removed_like_the_plain_call()
    {
        var r = Snippets.Rewrite(Calls);
        await Snippets.AssertMutatedCompiles(r);

        var conditional = Removals(r, "Finish").Single();
        var plain = Removals(r, "FinishPlain").Single();
        await Assert.That(conditional.Category).IsEqualTo("BlockRemoval").Because(r.Dump());
        await Assert.That(conditional.Symbol).IsEqualTo(plain.Symbol);
        await Assert.That(conditional.Replacement).IsEqualTo(plain.Replacement);
        await Assert.That(conditional.LineText.Trim()).IsEqualTo("sink?.Flush();");
        await Assert.That(conditional.EndColumn - conditional.StartColumn).IsEqualTo("sink?.Flush();".Length);
    }

    [Test]
    public async Task A_chain_is_one_mutant_named_for_the_call_it_ends_in()
    {
        var r = Snippets.Rewrite(Calls);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Removals(r, "Through").Select(m => (m.LineText.Trim(), m.Category, m.Symbol)).ToArray())
            .IsEquivalentTo(new[]
            {
                ("s?.Next.Flush();", "BlockRemoval", "remove Flush()"),
                ("s?.Self()?.Flush();", "BlockRemoval", "remove Flush()"),
                ("all[0]?.Self().Flush();", "BlockRemoval", "remove Flush()"),
            }).Because(r.Dump());
    }

    [Test]
    public async Task A_discarded_result_is_CallRemovals_and_only_behind_its_gate()
    {
        var closed = Snippets.Rewrite(Calls);
        await Assert.That(Removals(closed, "Tried")).IsEmpty().Because(closed.Dump());

        var open = Snippets.Rewrite(Calls, gated: [GatedOperator.CallRemoval]);
        await Snippets.AssertMutatedCompiles(open);
        await Assert.That(Removals(open, "Tried").Select(m => (m.Category, m.Symbol)).ToArray())
            .IsEquivalentTo(new[] { ("CallRemoval", "remove TryFlush()") }).Because(open.Dump());
    }

    [Test]
    public async Task Leaves_alone_every_shape_the_plain_call_would_keep()
    {
        var r = Snippets.Rewrite(NotRemovable, gated: [GatedOperator.CallRemoval]);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Where(m => m.Category is "BlockRemoval" or "CallRemoval")).IsEmpty()
            .Because($"every statement here is refused\n{r.Dump()}");
    }

    [Test]
    public async Task Activating_the_mutant_skips_the_call_and_null_still_runs()
    {
        var r = Snippets.Rewrite(Calls);
        var asm = r.LoadMutated();
        var id = Removals(r, "Finish").Single().Id;
        var sinkType = asm.GetType("Probe.CountingSink")!;

        int Run(bool withSink) =>
            (int)Snippets.Call(asm, "Probe.Api", "Run", withSink ? Activator.CreateInstance(sinkType) : null)!;

        await Assert.That(Run(true)).IsEqualTo(1);
        await Assert.That(Activation.With(id, () => Run(true))).IsEqualTo(0);
        await Assert.That(Activation.With(id, () => Run(false))).IsEqualTo(-1);
    }

    // With --null-handling the one statement carries both: the removal guards the switch null
    // handling made, so neither hides the other and each runs on its own.
    [Test]
    public async Task With_null_handling_on_the_statement_carries_both_mutants()
    {
        var r = Snippets.Rewrite(Calls, gated: [GatedOperator.NullHandling]);
        await Snippets.AssertMutatedCompiles(r);
        var asm = r.LoadMutated();
        var removed = Removals(r, "Finish").Single();
        var unguarded = r.In("Finish").Single(m => m.Category == "NullHandling");
        await Assert.That(removed.Category).IsEqualTo("BlockRemoval").Because(r.Dump());
        await Assert.That(unguarded.Replacement).IsEqualTo("sink.Flush();").Because(r.Dump());
        var sinkType = asm.GetType("Probe.CountingSink")!;

        object? Run(bool withSink)
        {
            try
            {
                return Snippets.Call(asm, "Probe.Api", "Run", withSink ? Activator.CreateInstance(sinkType) : null);
            }
            catch (System.Reflection.TargetInvocationException e)
            {
                return e.InnerException?.GetType();
            }
        }

        await Assert.That(Run(true)).IsEqualTo(1);
        await Assert.That(Run(false)).IsEqualTo(-1);
        await Assert.That(Activation.With(removed.Id, () => Run(true))).IsEqualTo(0);
        await Assert.That(Activation.With(removed.Id, () => Run(false))).IsEqualTo(-1);
        await Assert.That(Activation.With(unguarded.Id, () => Run(true))).IsEqualTo(1);
        await Assert.That(Activation.With(unguarded.Id, () => Run(false))).IsEqualTo(typeof(NullReferenceException));
    }
}
