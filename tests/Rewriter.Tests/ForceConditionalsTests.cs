using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// Conditional forcing on C# — replace a condition with <c>true</c> and with
/// <c>false</c>, the csc half of fsc-mutato's <c>ForcedConditional</c> row. The roadmap's
/// verdict on this row was never split by sub-shape, so the symbol carries both splits the
/// measurement disposes on: WHERE the condition sits (ternary, else-less <c>if</c>,
/// <c>if</c>/<c>else</c>, loop) and WHAT it is (bare bool, comparison, pattern, negation,
/// compound). Three properties are pinned:
///
/// 1. <b>It is closed by default</b>, except for the two sub-shapes measured
///    default-on: a ternary and an <c>if</c>/<c>else</c> whose condition is a bare bool.
/// 2. <b>One site, one operator.</b> Force-false on an else-less jump-bodied <c>if</c> is
///    guard removal and is never offered here; loops are forced false only.
/// 3. <b>Refusals are compiled.</b> A constant condition (reachability), a declaring
///    condition and a condition that is what assigns an outer local (definite assignment)
///    would each be an unattributable error outside the schema that reverts the file.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class ForceConditionalsTests
{
    private const string Shapes = """
        namespace Probe;

        public sealed class Ctx
        {
            public bool IsInList { get; set; }
        }

        public static class Shapes
        {
            // The Html2Markdown survivor shape: a bare-bool ternary nothing else mutates.
            public static string Para(Ctx c, string s) => c.IsInList ? s : s + "\n";

            public static int Min(int a, int b) => a < b ? a : b;

            public static int Not(bool f) => !f ? 1 : 2;

            public static int Typed(object o) => o is string ? 1 : 0;

            public static int Either(bool f)
            {
                if (f) { return 1; } else { return 2; }
            }

            public static int Bump(Ctx c)
            {
                var n = 0;
                if (c.IsInList) n = 1;
                return n;
            }

            public static int Both(bool a, bool b)
            {
                var n = 0;
                if (a && b) { n = 1; }
                return n;
            }

            // The guard shape: force-false here is --guard-removal's mutant, not this row's.
            public static int Clamp(int n)
            {
                if (n < 0) return 0;
                return n;
            }

            // A bare-bool guard: forced true only, as Clamp.
            public static int Halt(bool done)
            {
                if (done) return 0;
                return 1;
            }

            public static int Count(int n)
            {
                var i = 0;
                while (i < n) i++;
                return i;
            }

            public static int Once(int n)
            {
                var i = 0;
                do { i++; } while (i < n);
                return i;
            }

            public static int Sum(int n)
            {
                var s = 0;
                for (var i = 0; i < n; i++) s += i;
                return s;
            }
        }
        """;

    private static string[] Symbols(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "ForcedConditional").Select(m => m.Symbol).Order().ToArray();

    [Test]
    public async Task Only_the_bare_bool_ternary_and_if_else_are_forced_with_the_gate_closed()
    {
        // The default-on sub-shapes (docs/wayfinder/FORCE-CONDITIONALS.md): every other
        // site is gated, and a gated row must never turn itself on.
        var closed = Snippets.Rewrite(Shapes);
        await Snippets.AssertMutatedCompiles(closed);
        var rows = closed.Catalog.Where(m => m.Category == "ForcedConditional")
            .Select(m => $"{m.MethodName}: {m.Symbol}").Order().ToArray();
        await Assert.That(rows).IsEquivalentTo(new[]
        {
            "Either: force if-else false (bare)",
            "Either: force if-else true (bare)",
            "Para: force ternary false (bare)",
            "Para: force ternary true (bare)",
        }).Because(closed.Dump());

        var open = Snippets.Rewrite(Shapes, gated: [GatedOperator.ForceConditionals]);
        await Assert.That(open.Catalog.Where(m => m.Category == "ForcedConditional")).IsNotEmpty();
    }

    [Test]
    public async Task The_bare_if_gate_opens_only_bare_bool_if_conditions()
    {
        // --bare-if-conditions opens the else-less `if` over a bare bool, the bare-bool site the
        // default leaves closed. Comparison, negation, pattern and compound conditions and
        // loops stay behind --force-conditionals.
        var r = Snippets.Rewrite(Shapes, gated: [GatedOperator.BareIfConditions]);
        await Snippets.AssertMutatedCompiles(r);
        var rows = r.Catalog.Where(m => m.Category == "ForcedConditional")
            .Select(m => $"{m.MethodName}: {m.Symbol}").Order().ToArray();
        await Assert.That(rows).IsEquivalentTo(new[]
        {
            "Bump: force if false (bare)",
            "Bump: force if true (bare)",
            "Either: force if-else false (bare)",
            "Either: force if-else true (bare)",
            "Halt: force if true (bare)",
            "Para: force ternary false (bare)",
            "Para: force ternary true (bare)",
        }).Because(r.Dump());

        // With the wider flag on too, the bare sites carry the same mutants: one site, one schema.
        var both = Snippets.Rewrite(Shapes, gated: [GatedOperator.BareIfConditions, GatedOperator.ForceConditionals]);
        await Snippets.AssertMutatedCompiles(both);
        var wide = Snippets.Rewrite(Shapes, gated: [GatedOperator.ForceConditionals]);
        await Assert.That(both.Catalog.Where(m => m.Category == "ForcedConditional").Select(m => m.Symbol).Order())
            .IsEquivalentTo(wide.Catalog.Where(m => m.Category == "ForcedConditional").Select(m => m.Symbol).Order());
    }

    [Test]
    public async Task Labels_every_site_with_its_sub_shape_and_condition_kind()
    {
        var r = Snippets.Rewrite(Shapes, gated: [GatedOperator.ForceConditionals]);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Symbols(r, "Para"))
            .IsEquivalentTo(new[] { "force ternary false (bare)", "force ternary true (bare)" }).Because(r.Dump());
        await Assert.That(Symbols(r, "Min"))
            .IsEquivalentTo(new[] { "force ternary false (comparison)", "force ternary true (comparison)" }).Because(
                r.Dump());
        await Assert.That(Symbols(r, "Not"))
            .IsEquivalentTo(new[] { "force ternary false (negation)", "force ternary true (negation)" }).Because(
                r.Dump());
        await Assert.That(Symbols(r, "Typed"))
            .IsEquivalentTo(new[] { "force ternary false (pattern)", "force ternary true (pattern)" }).Because(r.Dump());
        await Assert.That(Symbols(r, "Either"))
            .IsEquivalentTo(new[] { "force if-else false (bare)", "force if-else true (bare)" }).Because(r.Dump());
        await Assert.That(Symbols(r, "Bump"))
            .IsEquivalentTo(new[] { "force if false (bare)", "force if true (bare)" }).Because(r.Dump());
        await Assert.That(Symbols(r, "Both"))
            .IsEquivalentTo(new[] { "force if false (compound)", "force if true (compound)" }).Because(r.Dump());

        // Loops: forced false only — a loop forced true ends only when the loop guard trips.
        await Assert
            .That(Symbols(r, "Count"))
            .IsEquivalentTo(new[] { "force while false (comparison)" })
            .Because(r.Dump());
        await Assert.That(Symbols(r, "Once")).IsEquivalentTo(new[] { "force do false (comparison)" }).Because(r.Dump());
        await Assert.That(Symbols(r, "Sum")).IsEquivalentTo(new[] { "force for false (comparison)" }).Because(r.Dump());

        foreach (var m in r.Catalog.Where(m => m.Category == "ForcedConditional"))
        {
            await Assert.That(m.Replacement).IsEqualTo(m.Symbol.Contains(" true ") ? "true" : "false");
        }
    }

    [Test]
    public async Task Never_forces_a_guard_false_so_it_never_shares_a_site_with_guard_removal()
    {
        var alone = Snippets.Rewrite(Shapes, gated: [GatedOperator.ForceConditionals]);
        await Assert.That(Symbols(alone, "Clamp")).IsEquivalentTo(new[] { "force if true (comparison)" })
            .Because($"force-false on a jump-bodied else-less if IS guard removal (#357)\n{alone.Dump()}");
        await Assert.That(Symbols(alone, "Halt")).IsEquivalentTo(new[] { "force if true (bare)" })
            .Because(alone.Dump());

        var both = Snippets.Rewrite(Shapes, gated: [GatedOperator.GuardRemoval, GatedOperator.ForceConditionals]);
        await Snippets.AssertMutatedCompiles(both);
        var clamp = both.In("Clamp").Where(m => m.Category is "ForcedConditional" or "GuardRemoval")
            .Select(m => $"{m.Category}: {m.Symbol}").Order().ToArray();
        await Assert.That(clamp).IsEquivalentTo(new[]
        {
            "ForcedConditional: force if true (comparison)",
            "GuardRemoval: remove return guard",
        }).Because(both.Dump());
    }

    [Test]
    public async Task Refuses_conditions_whose_forcing_would_not_compile()
    {
        const string Refused = """
            namespace Probe;

            using System.Linq.Expressions;

            public readonly struct Tri
            {
                private readonly int _v;
                public Tri(int v) => _v = v;
                public static bool operator true(Tri t) => t._v > 0;
                public static bool operator false(Tri t) => t._v < 0;
            }

            public static class Refused
            {
                private const bool Debug = false;
                private const int K = Debug ? 1 : 2;

                // Literal and constant conditions: forcing is a no-op or Boolean's mutant,
                // and a non-constant IsActive() changes reachability.
                public static int Spin(int n)
                {
                    while (true)
                    {
                        return n--;
                    }
                }

                public static int Flagged() => Debug ? 1 : K;

                // Declares a variable the body reads: forced true reads it unassigned.
                public static int Narrow(object o)
                {
                    if (o is string s) return s.Length;
                    return 0;
                }

                public static int Found(Dictionary<string, int> d) => d.TryGetValue("k", out var v) ? v : 0;

                // The condition is what assigns an OUTER local: forced true skips the write.
                public static int Outer(Dictionary<string, int> d)
                {
                    int v;
                    if (d.TryGetValue("k", out v)) return v;
                    return 0;
                }

                // Not bool: a user type's operator true has no common type with `true`.
                public static int Truthy(Tri t)
                {
                    if (t) return 1;
                    return 0;
                }

                // The condition IS the assignment: forced, it skips the only write (CS0165).
                public static bool Assigns(bool flag)
                {
                    bool b;
                    if (b = flag) { }
                    return b;
                }

                public static bool AssignsInTernary(bool flag)
                {
                    bool b;
                    var n = (b = flag) ? 1 : 2;
                    return b && n > 0;
                }

                // Expression trees: an IsActive() call would be translated, not run.
                public static Expression<Func<bool, int>> Tree() => f => f ? 1 : 2;
            }
            """;

        var r = Snippets.Rewrite(Refused, gated: [GatedOperator.ForceConditionals]);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Where(m => m.Category == "ForcedConditional")).IsEmpty()
            .Because($"every site here is a refusal\n{r.Dump()}");
    }

    [Test]
    public async Task Each_forcing_is_inert_at_baseline_and_live_when_selected()
    {
        var r = Snippets.Rewrite(Shapes, gated: [GatedOperator.ForceConditionals]);
        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        // Inputs chosen so each condition is both true and false somewhere on the grid.
        var grid = new (string Method, object?[] Args)[]
        {
            ("Min", [1, 2]),
            ("Min", [2, 1]),
            ("Not", [true]),
            ("Not", [false]),
            ("Either", [true]),
            ("Either", [false]),
            ("Both", [true, true]),
            ("Both", [true, false]),
            ("Clamp", [-1]),
            ("Clamp", [3]),
            ("Halt", [true]),
            ("Halt", [false]),
            ("Count", [3]),
            ("Once", [3]),
            ("Sum", [3]),
        };

        object? Probe(System.Reflection.Assembly asm, (string Method, object?[] Args) p) =>
            Snippets.Call(asm, "Probe.Shapes", p.Method, p.Args);

        foreach (var p in grid)
        {
            await Assert.That(Probe(mutated, p)).IsEqualTo(Probe(pristine, p))
                .Because($"instrumentation changed inactive behaviour at {p.Method}");
        }

        foreach (var m in r.Catalog.Where(m => m.Category == "ForcedConditional"
            && grid.Any(p => p.Method == m.MethodName)))
        {
            var live = grid.Where(p => p.Method == m.MethodName)
                .Any(p => !Equals(Activation.With(m.Id, () => Probe(mutated, p)), Probe(pristine, p)));
            await Assert.That(live).IsTrue().Because($"forcing is catalogued but dead:\n  {m}\n{r.Dump()}");
        }
    }
}
