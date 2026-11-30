using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// Assignment removal (#361) — the operator that DELETES a simple assignment statement.
/// Three things are pinned here, and the middle one is what lets the row ship at all:
///
/// 1. <b>It is closed by default.</b> A gated row must never turn itself on (#191).
/// 2. <b>It cannot produce CS0165.</b> The schema makes the statement conditional, so a
///    local assigned only there would be "possibly unassigned" at every later read. The
///    operator asks Roslyn's definite-assignment analysis instead of guessing from syntax:
///    a target that is already definitely assigned on entry to the statement stays so
///    afterwards. The shapes that would break the argument if it were wrong — a local
///    assigned once and then read, an <c>out</c> parameter, a chained write, a
///    <c>stackalloc</c> — are compiled here rather than reasoned about.
/// 3. <b>The target kind and the enclosing member are carried on the mutant.</b> #361's
///    V hypothesis is about constructor parameter-to-field writes and its N worry is
///    about never-read options fields; the two have to be scorable apart.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class AssignmentRemovalTests
{
    private const string Assignments = """
        namespace Probe;

        public sealed class Widget
        {
            private readonly int _size;
            private string _name = "";
            public int Count;
            // block-bodied on purpose: an expression-bodied `set => _name = value;` is not
            // a STATEMENT, so it is outside this operator's shape (and outside #354's count)
            public string Name { get => _name; set { _name = value; } }

            // ctor parameter-to-field — the shape the audited sample was full of
            public Widget(int size) { _size = size; }

            public int Size => _size;
            public int[] Slots = new int[4];
        }

        public struct Point
        {
            public int X;
        }

        public static class Api
        {
            public static int Sized(int n)
            {
                var w = new Widget(n);
                return w.Size;
            }

            // setter backing-field write, reached through the property
            public static string Named(string s)
            {
                var w = new Widget(1);
                w.Name = s;                 // property assignment on another object
                return w.Name;
            }

            // field write in an ordinary method body
            public static int Counted(Widget w, int n)
            {
                w.Count = n;
                return w.Count;
            }

            // local with an initialiser, reassigned — definitely assigned on entry
            public static int Reassigned(int n)
            {
                var v = 0;
                v = n;
                return v;
            }

            // array element
            public static int Slotted(int n)
            {
                var w = new Widget(1);
                w.Slots[2] = n;
                return w.Slots[2];
            }

            // a value-type field on a local that is ALREADY definitely assigned: removable,
            // the half of the receiver check that must not over-refuse
            public static int Pointed(int n)
            {
                var p = new Point();
                p.X = n;
                return p.X;
            }
        }
        """;

    // Shapes the operator must NOT touch. Each is a real compile hazard: the schema turns
    // the write into a conditional one, and every later read of a variable assigned ONLY
    // there is CS0165 (or CS0177 for an out parameter).
    private const string NotRemovable = """
        namespace Probe;

        public struct Pair
        {
            public int A;
            public int B;
            // struct ctor: every field must be definitely assigned before it returns
            public Pair(int a, int b) { A = a; B = b; }
        }

        public static class Excluded
        {
            // local declared without an initialiser, assigned once, then read
            public static int Once(int n)
            {
                int v;
                v = n;
                return v;
            }

            // assigned on only one path before this statement
            public static int Branch(bool c, int n)
            {
                int v;
                if (c) v = 1;
                v = n;
                return v;
            }

            // out parameter
            public static void Out(int n, out int result)
            {
                result = n;
            }

            // chained write — the inner target would go conditional too
            public static int Chain(int n)
            {
                int a, b;
                a = b = n;
                return a + b;
            }

            // RHS writes an out argument
            public static int ViaOut(string s)
            {
                int parsed;
                var ok = false;
                ok = int.TryParse(s, out parsed);
                return ok ? parsed : -1;
            }

            // stackalloc must not escape the schema's block
            public static int Stack(int n)
            {
                Span<int> s = stackalloc int[1];
                s = stackalloc int[2];
                return s.Length + n;
            }

            // deconstruction into existing locals
            public static int Swap(int x, int y)
            {
                (x, y) = (y, x);
                return x - y;
            }

            // a struct local made definitely assigned BY these writes: field-wise
            // initialisation is the ONE way a value-type field write is what assigns its
            // own variable, and a conditional write leaves every later read CS0170
            public static int FieldWise(int n)
            {
                Pair p;
                p.A = n;
                p.B = n;
                return p.A + p.B;
            }

            // the same shape through an `out` struct parameter — CS0177 at the exit
            public static void OutPair(int n, out Pair p)
            {
                p.A = n;
                p.B = n;
            }
        }
        """;

    [Test]
    public async Task Emits_nothing_unless_the_gate_is_open()
    {
        var closed = Snippets.Rewrite(Assignments);
        await Assert.That(closed.Catalog.Where(m => m.Category == "AssignmentRemoval")).IsEmpty()
            .Because($"a gated row must never turn itself on (#191)\n{closed.Dump()}");

        var open = Snippets.Rewrite(Assignments, gated: [GatedOperator.AssignmentRemoval]);
        await Assert.That(open.Catalog.Where(m => m.Category == "AssignmentRemoval")).IsNotEmpty();
    }

    [Test]
    public async Task Removes_each_plain_assignment_and_labels_target_and_member()
    {
        var r = Snippets.Rewrite(Assignments, gated: [GatedOperator.AssignmentRemoval]);
        await Snippets.AssertMutatedCompiles(r);

        string[] Symbols(string method) =>
            r.In(method).Where(m => m.Category == "AssignmentRemoval").Select(m => m.Symbol).Order().ToArray();

        await Assert.That(Symbols(".ctor")).IsEquivalentTo(new[] { "remove ctor field assignment" }).Because(r.Dump());
        await Assert
            .That(Symbols("set_Name"))
            .IsEquivalentTo(new[] { "remove setter field assignment" })
            .Because(r.Dump());
        await Assert.That(Symbols("Named")).IsEquivalentTo(new[] { "remove property assignment" }).Because(r.Dump());
        await Assert.That(Symbols("Counted")).IsEquivalentTo(new[] { "remove field assignment" }).Because(r.Dump());
        await Assert.That(Symbols("Reassigned")).IsEquivalentTo(new[] { "remove local assignment" }).Because(r.Dump());
        await Assert.That(Symbols("Slotted")).IsEquivalentTo(new[] { "remove element assignment" }).Because(r.Dump());
        await Assert.That(Symbols("Pointed")).IsEquivalentTo(new[] { "remove field assignment" }).Because(r.Dump());

        // Removal is spelled as an empty replacement — the same convention BlockRemoval uses.
        foreach (var m in r.Catalog.Where(m => m.Category == "AssignmentRemoval"))
        {
            await Assert.That(m.Replacement).IsEqualTo("");
        }
    }

    [Test]
    public async Task Leaves_alone_every_write_whose_removal_would_not_compile()
    {
        var r = Snippets.Rewrite(NotRemovable, gated: [GatedOperator.AssignmentRemoval]);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "AssignmentRemoval")).IsEmpty()
            .Because($"every write here is one the schema cannot make conditional\n{r.Dump()}");
    }

    [Test]
    public async Task A_local_assigned_on_every_prior_path_is_removable()
    {
        // The positive half of the CS0165 claim: definite assignment is a flow fact, not a
        // "has an initialiser" fact. `v` has none, but by the time the third write runs
        // every path has assigned it — Roslyn says so, and the mutant compiles.
        const string Flow = """
            namespace Probe;

            public static class Paths
            {
                public static int Third(bool c, int n)
                {
                    int v;
                    if (c) v = 1; else v = 2;
                    v = n;
                    return v;
                }

                public static void Loop(int n, System.Collections.Generic.List<int> sink)
                {
                    int i = 0;
                    while (i < n)
                    {
                        sink.Add(i);
                        i = i + 1;
                    }
                }
            }
            """;

        var r = Snippets.Rewrite(Flow, gated: [GatedOperator.AssignmentRemoval]);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.In("Third").Where(m => m.Category == "AssignmentRemoval").Select(m => m.Symbol))
            .IsEquivalentTo(new[] { "remove local assignment" }).Because(r.Dump());
        await Assert.That(r.In("Loop").Where(m => m.Category == "AssignmentRemoval").Select(m => m.Symbol))
            .IsEquivalentTo(new[] { "remove local assignment" }).Because(r.Dump());
    }

    [Test]
    public async Task Each_removal_is_inert_at_baseline_and_live_when_selected()
    {
        var r = Snippets.Rewrite(Assignments, gated: [GatedOperator.AssignmentRemoval]);
        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        var grid = new (string Method, object?[] Args)[]
        {
            ("Sized", [7]),
            ("Named", ["x"]),
            ("Reassigned", [5]),
            ("Slotted", [9]),
            ("Pointed", [11]),
        };

        object? Probe(System.Reflection.Assembly asm, (string Method, object?[] Args) p) =>
            Snippets.Call(asm, "Probe.Api", p.Method, p.Args);

        foreach (var p in grid)
        {
            await Assert.That(Probe(mutated, p)).IsEqualTo(Probe(pristine, p))
                .Because($"instrumentation changed inactive behaviour at {p.Method}");
        }

        // Every removal reached by the grid must be observable on it — including the ctor
        // and setter writes, which the grid reaches through Sized and Named.
        foreach (var m in r.Catalog.Where(m => m.Category == "AssignmentRemoval" && m.MethodName != "Counted"))
        {
            var live = grid.Any(p => !Equals(Activation.With(m.Id, () => Probe(mutated, p)), Probe(pristine, p)));
            await Assert.That(live).IsTrue().Because($"removal is catalogued but dead:\n  {m}\n{r.Dump()}");
        }
    }
}
