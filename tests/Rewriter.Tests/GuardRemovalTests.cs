using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// Guard-clause removal (#357) — the operator that DELETES an else-less `if` whose whole
/// body is a jump. Three things are pinned here, and the middle one is the reason the row
/// could ship at all:
///
/// 1. <b>It is closed by default.</b> A gated row must never turn itself on (#191).
/// 2. <b>It cannot produce CS0161.</b> The general jump/`return`/`throw`/`yield` removal
///    row is parked behind flow-validity analysis — removal must not create "not all code
///    paths return". The constrained guard shape dodges it *by construction*: the schema
///    keeps the original statement and makes it conditional on <c>IsActive()</c>, so the
///    compiler sees exactly the guard-not-taken fall-through the original `if` already
///    forced it to accept. That is an argument, so the shapes that would break it if it
///    were wrong — value-returning bodies, `if`/`else` where both arms return, a guard
///    that is the last statement — are compiled here rather than reasoned about.
/// 3. <b>Guard position is carried on the mutant.</b> A precondition and a mid-algorithm
///    early exit are different animals and have to be scorable apart.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class GuardRemovalTests
{
    private const string Guards = """
        namespace Probe;

        public static class Api
        {
            // throw guard, opening run
            public static int Length(string? s)
            {
                if (s is null) throw new ArgumentNullException(nameof(s));
                return s.Length;
            }

            // bare `return;` guard, braced spelling
            public static void Maybe(bool skip, System.Collections.Generic.List<int> sink)
            {
                if (skip) { return; }
                sink.Add(1);
            }

            // `return v;` guard — the shape whose removal has to leave a returning method
            public static int Clamp(int n)
            {
                if (n < 0) return 0;
                return n;
            }

            // mid-algorithm early exit — deliberately the FOURTH statement, past the
            // opening run, so the position split is exercised and not just asserted
            public static int Pick(int a, int b)
            {
                var x = a;
                var y = b;
                var seen = x + y;
                if (x != y) return x > y ? x : y;
                return seen;
            }
        }
        """;

    // Shapes the operator must NOT touch. Each would be a real compile hazard if it did:
    // dropping an if/else deletes every return on the path (CS0161), and a multi-statement
    // body is a branch, not a precondition.
    private const string NotGuards = """
        namespace Probe;

        public static class Excluded
        {
            // both arms return — removing the whole `if` leaves nothing returning
            public static int Either(bool c)
            {
                if (c) return 1; else return 2;
            }

            // multi-statement body: a real branch body, not the guard idiom
            public static int Two(bool c, System.Collections.Generic.List<int> sink)
            {
                if (c) { sink.Add(1); return 0; }
                return 1;
            }

            // body is not a jump at all
            public static int Assign(bool c)
            {
                var n = 0;
                if (c) n = 1;
                return n;
            }
        }
        """;

    [Test]
    public async Task Emits_nothing_unless_the_gate_is_open()
    {
        var closed = Snippets.Rewrite(Guards);
        await Assert.That(closed.Catalog.Where(m => m.Category == "GuardRemoval")).IsEmpty()
            .Because($"a gated row must never turn itself on (#191)\n{closed.Dump()}");

        var open = Snippets.Rewrite(Guards, gated: [GatedOperator.GuardRemoval]);
        await Assert.That(open.Catalog.Where(m => m.Category == "GuardRemoval")).IsNotEmpty();
    }

    [Test]
    public async Task Removes_every_jump_bodied_guard_and_labels_its_position()
    {
        var r = Snippets.Rewrite(Guards, gated: [GatedOperator.GuardRemoval]);
        await Snippets.AssertMutatedCompiles(r);

        string[] Symbols(string method) =>
            r.In(method).Where(m => m.Category == "GuardRemoval").Select(m => m.Symbol).Order().ToArray();

        // One mutant per guard, and the symbol carries BOTH splits #354 measured: jump kind
        // (throw / return) and position (opening run = a precondition, otherwise a
        // mid-algorithm early exit).
        await Assert.That(Symbols("Length")).IsEquivalentTo(new[] { "remove throw guard" }).Because(r.Dump());
        await Assert.That(Symbols("Maybe")).IsEquivalentTo(new[] { "remove return guard" }).Because(r.Dump());
        await Assert.That(Symbols("Clamp")).IsEquivalentTo(new[] { "remove return guard" }).Because(r.Dump());
        await Assert.That(Symbols("Pick")).IsEquivalentTo(new[] { "remove return early-exit" }).Because(r.Dump());

        // Removal is spelled as an empty replacement — the same convention BlockRemoval uses.
        foreach (var m in r.Catalog.Where(m => m.Category == "GuardRemoval"))
        {
            await Assert.That(m.Replacement).IsEqualTo("");
        }
    }

    [Test]
    public async Task Leaves_if_else_and_multi_statement_bodies_alone()
    {
        var r = Snippets.Rewrite(NotGuards, gated: [GatedOperator.GuardRemoval]);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "GuardRemoval")).IsEmpty()
            .Because($"only an else-less `if` with a jump body is a guard\n{r.Dump()}");
    }

    [Test]
    public async Task Removing_a_guard_never_leaves_a_method_that_does_not_return()
    {
        // The CS0161 claim, compiled rather than argued: every value-returning shape where
        // the guard's jump is load-bearing for definite-return. `Only` is the sharp one —
        // its guard is the sole `return` in the method, and it still compiles because the
        // schema leaves the `throw` after it reachable.
        const string Returning = """
            namespace Probe;

            public static class Flow
            {
                public static int Only(bool c)
                {
                    if (c) return 1;
                    throw new InvalidOperationException();
                }

                public static int Last(bool c, int n)
                {
                    if (c) return 0;
                    if (n > 5) return n;
                    return -1;
                }

                public static string Nested(string? s, bool deep)
                {
                    if (s is null) throw new ArgumentNullException(nameof(s));
                    if (deep)
                        if (s.Length == 0) return "empty";
                    return s;
                }
            }
            """;

        var r = Snippets.Rewrite(Returning, gated: [GatedOperator.GuardRemoval]);
        await Assert.That(r.Catalog.Where(m => m.Category == "GuardRemoval")).IsNotEmpty();
        await Snippets.AssertMutatedCompiles(r);
    }

    [Test]
    public async Task Leaves_alone_a_guard_whose_condition_declares_a_variable()
    {
        // A pattern variable or `out var` declared in an `if` CONDITION is scoped to the
        // ENCLOSING block, not to the `if` — which is exactly why the jump-bodied idiom
        // works: `text` is definitely assigned on the fall-through path. Wrapping the `if`
        // in the schema's block re-scopes the declaration into it, and every later use
        // becomes CS0103 — reported at `Use(text)`, OUTSIDE the schema, so the backstop
        // cannot pin it on an IsActive() id and reverts the whole file, silently taking every
        // innocent mutant in it with it. BlockRemoval already refuses this shape
        // (`DeclaresVariable`, `M(out var x);`); removal of a guard has to refuse it too.
        const string Declaring = """
            namespace Probe;

            public static class Narrowing
            {
                public static int Length(object value)
                {
                    if (value is not string text) return 0;
                    return text.Length;
                }

                public static int Lookup(System.Collections.Generic.Dictionary<string, int> map, string key)
                {
                    if (!map.TryGetValue(key, out var found)) return -1;
                    return found;
                }
            }
            """;

        var r = Snippets.Rewrite(Declaring, gated: [GatedOperator.GuardRemoval]);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Where(m => m.Category == "GuardRemoval")).IsEmpty()
            .Because($"the guard's condition declares a variable the code BELOW it uses\n{r.Dump()}");
    }

    [Test]
    public async Task Each_removal_is_inert_at_baseline_and_live_when_selected()
    {
        var r = Snippets.Rewrite(Guards, gated: [GatedOperator.GuardRemoval]);
        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        // Inputs chosen so each guard is BOTH taken and not taken somewhere on the grid —
        // a removal is only observable on the input that trips the guard.
        var grid = new (string Method, object?[] Args)[]
        {
            ("Length", [null]),
            ("Length", ["ab"]),
            ("Clamp", [-3]),
            ("Clamp", [7]),
            ("Pick", [1, 9]),
            ("Pick", [4, 4]),
        };

        object? Probe(System.Reflection.Assembly asm, (string Method, object?[] Args) p)
        {
            try
            {
                return Snippets.Call(asm, "Probe.Api", p.Method, p.Args);
            }
            catch (System.Reflection.TargetInvocationException e)
            {
                // A thrown guard IS the observable — but reflection wraps it, and the whole
                // point of removing `if (s is null) throw` is that the call degrades into a
                // DIFFERENT exception downstream. Unwrap, or every throw looks alike.
                return (e.InnerException ?? e).GetType().Name;
            }
        }

        foreach (var p in grid)
        {
            await Assert.That(Probe(mutated, p)).IsEqualTo(Probe(pristine, p))
                .Because($"instrumentation changed inactive behaviour at {p.Method}");
        }

        foreach (var m in r.In("Length").Concat(r.In("Clamp")).Concat(r.In("Pick"))
            .Where(m => m.Category == "GuardRemoval"))
        {
            var live = grid.Any(p => !Equals(Activation.With(m.Id, () => Probe(mutated, p)), Probe(pristine, p)));
            await Assert.That(live).IsTrue().Because($"removal is catalogued but dead:\n  {m}\n{r.Dump()}");
        }
    }
}
