using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// Call removal (#418) — BlockRemoval's statement-position rule extended past void calls: a
/// call statement whose result is discarded (<c>list.Remove(x);</c>, <c>sb.Append(y);</c>,
/// <c>dict.TryAdd(k, v);</c>) is deleted. What is pinned here:
///
/// 1. <b>It is closed by default.</b> A gated row must never turn itself on (#191).
/// 2. <b>One mutant per statement.</b> A fluent chain is removed whole, once; a void call is
///    still BlockRemoval's and never also CallRemoval's, and BlockRemoval's own rows do not
///    move when the gate opens.
/// 3. <b>The refusals compile.</b> Each shape the operator leaves alone is compiled with the
///    gate open, not argued about: declaration and <c>out</c> arguments, registry contexts,
///    awaited calls, expression-bodied members and lambdas, conditional access.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class CallRemovalTests
{
    private const string Calls = """
        using System.Text;

        namespace Probe;

        public static class Ext
        {
            public static int PushCount(this Stack<int> s, int v) { s.Push(v); return s.Count; }
        }

        public static class Api
        {
            private static int _n;

            public static int Removed(List<int> list, int x)
            {
                list.Remove(x);
                return list.Count;
            }

            public static string Appended(string y)
            {
                var sb = new StringBuilder();
                sb.Append(y);
                return sb.ToString();
            }

            public static int Added(Dictionary<string, int> d, string k, int v)
            {
                d.TryAdd(k, v);
                return d.Count;
            }

            // a fluent chain: the statement is ONE call whose receiver is another call
            public static string Chained(string a, string b)
            {
                var sb = new StringBuilder();
                sb.Append(a).Append(b);
                return sb.ToString();
            }

            // the static and the extension spelling of one call are one mutant each
            public static int Pushed(Stack<int> s, int v)
            {
                s.PushCount(v);
                Ext.PushCount(s, v);
                return s.Count;
            }

            public static int Counted()
            {
                Interlocked.Increment(ref _n);
                return _n;
            }

            public static int Invoked(Func<int, int> f)
            {
                f(1);
                return 0;
            }

            public static int Embedded(bool c, HashSet<int> set, int x)
            {
                if (c) set.Add(x);
                return set.Count;
            }

            // a non-void call inside a void call's lambda: each statement has one owner
            public static int Nested(List<int> xs, HashSet<int> set)
            {
                xs.ForEach(x => { set.Add(x); });
                return set.Count;
            }
        }
        """;

    // Shapes the operator must NOT touch, each compiled with the gate open.
    private const string NotRemovable = """
        using System.Text;
        using Microsoft.Extensions.Logging;

        namespace Probe;

        public static class LoggerExt
        {
            // a logging extension that happens to return something: still only writes text
            public static bool Log(this ILogger log, string message) => true;
        }

        public sealed class Excluded
        {
            private readonly List<int> _list = new();
            private readonly ILogger _log;

            public Excluded(ILogger log) => _log = log;

            // declares a variable: the guard block would shrink its scope (CS0103)
            public int Declared(Dictionary<string, int> d, string k)
            {
                d.TryGetValue(k, out var v);
                return v;
            }

            // assigns an outer local through `out`: conditional, so CS0165 at the read
            public int Outer(string s)
            {
                int n;
                int.TryParse(s, out n);
                return n;
            }

            // a registry context: removing it is an equivalent mutant
            public void Logged()
            {
                _log.Log("logged");
            }

            // awaited: the statement is an await, not a call
            public async Task<int> Awaited()
            {
                await NextAsync();
                return 1;
            }

            private static Task<int> NextAsync() => Task.FromResult(1);

            // expression-bodied member and expression lambda: no statement to remove
            public void Drop(int x) => _list.Remove(x);

            public void Each(List<int> xs, HashSet<int> set) => xs.ForEach(x => set.Add(x));

            // conditional access: BlockRemoval leaves `x?.M();` alone, and so does this
            public void Maybe(StringBuilder? sb) { sb?.Append("x"); }

            // an explicit discard is an assignment, not a call statement
            public void Discarded(int x) { _ = _list.Remove(x); }
        }
        """;

    private static IEnumerable<Mutant> Removals(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "CallRemoval");

    [Test]
    public async Task Emits_nothing_unless_the_gate_is_open()
    {
        var closed = Snippets.Rewrite(Calls);
        await Assert.That(closed.Catalog.Where(m => m.Category == "CallRemoval")).IsEmpty()
            .Because($"a gated row must never turn itself on (#191)\n{closed.Dump()}");

        var open = Snippets.Rewrite(Calls, gated: [GatedOperator.CallRemoval]);
        await Assert.That(open.Catalog.Where(m => m.Category == "CallRemoval")).IsNotEmpty();
    }

    [Test]
    public async Task Removes_each_discarded_result_call_statement_once()
    {
        var r = Snippets.Rewrite(Calls, gated: [GatedOperator.CallRemoval]);
        await Snippets.AssertMutatedCompiles(r);

        async Task Expect(string method, params string[] symbols) =>
            await Assert.That(Removals(r, method).Select(m => m.Symbol).Order().ToArray())
                .IsEquivalentTo(symbols.Order().ToArray()).Because(r.Dump());

        await Expect("Removed", "remove Remove()");
        await Expect("Appended", "remove Append()");
        await Expect("Added", "remove TryAdd()");
        await Expect("Chained", "remove Append()");
        await Expect("Pushed", "remove PushCount()", "remove PushCount()");
        await Expect("Counted", "remove Increment()");
        await Expect("Invoked", "remove Invoke()");
        await Expect("Embedded", "remove Add()");
        await Expect("Nested", "remove Add()");

        // Removal is spelled as an empty replacement over the whole statement, as BlockRemoval's is.
        var chained = Removals(r, "Chained").Single();
        await Assert.That(chained.Replacement).IsEqualTo("");
        await Assert.That(chained.LineText.Trim()).IsEqualTo("sb.Append(a).Append(b);");
        await Assert.That(chained.EndColumn - chained.StartColumn).IsEqualTo("sb.Append(a).Append(b);".Length);
    }

    [Test]
    public async Task A_void_call_stays_BlockRemoval_and_its_rows_do_not_move()
    {
        var closed = Snippets.Rewrite(Calls);
        var open = Snippets.Rewrite(Calls, gated: [GatedOperator.CallRemoval]);

        // ForEach is void: BlockRemoval's, never CallRemoval's too.
        await Assert.That(open.In("Nested").Where(m => m.Category == "BlockRemoval").Select(m => m.Symbol))
            .IsEquivalentTo(new[] { "remove ForEach()" }).Because(open.Dump());

        static string[] Shipped(Rewritten r) => r.Catalog.Where(m => m.Category != "CallRemoval")
            .Select(m => $"{m.MethodName} {m.Category} {m.Symbol} {m.StartLine}:{m.StartColumn} {m.Replacement}")
            .Order().ToArray();

        await Assert.That(Shipped(open)).IsEquivalentTo(Shipped(closed));

        // No statement carries both removals.
        var spans = open.Catalog.Where(m => m.Category is "BlockRemoval" or "CallRemoval")
            .GroupBy(m => (m.StartLine, m.StartColumn, m.EndLine, m.EndColumn));
        await Assert.That(spans.Where(g => g.Count() > 1)).IsEmpty().Because(open.Dump());
    }

    [Test]
    public async Task Leaves_alone_every_shape_it_must_not_remove()
    {
        var r = Snippets.Rewrite(NotRemovable, gated: [GatedOperator.CallRemoval]);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "CallRemoval")).IsEmpty()
            .Because($"every statement here is refused\n{r.Dump()}");
    }

    [Test]
    public async Task A_look_alike_of_a_registry_call_is_still_removed()
    {
        // Audit.Log shares the logging name but its receiver is not an ILogger: the line it
        // records is a side effect a test can read back.
        const string Source = """
            namespace Probe;

            public sealed class Audit
            {
                public readonly List<string> Lines = new();
                public bool Log(string line) { Lines.Add(line); return true; }
            }

            public static class User
            {
                public static int Record(Audit audit)
                {
                    audit.Log("line");
                    return audit.Lines.Count;
                }
            }
            """;

        var r = Snippets.Rewrite(Source, gated: [GatedOperator.CallRemoval]);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(Removals(r, "Record").Select(m => m.Symbol))
            .IsEquivalentTo(new[] { "remove Log()" }).Because(r.Dump());
    }

    [Test]
    public async Task Activating_the_mutant_skips_the_call()
    {
        var r = Snippets.Rewrite(Calls, gated: [GatedOperator.CallRemoval]);
        var asm = r.LoadMutated();
        var id = Removals(r, "Removed").Single().Id;

        int Run() => (int)Snippets.Call(asm, "Probe.Api", "Removed", new List<int> { 1, 2, 3 }, 2)!;

        await Assert.That(Run()).IsEqualTo(2);
        await Assert.That(Activation.With(id, Run)).IsEqualTo(3);
    }
}
