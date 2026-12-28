namespace FscRewriter.Tests;

/// <summary>
/// The schemata wiring itself, verified per mutant (the F# twin of Rewriter.Tests'
/// ActivationTests): every catalogued mutant must be (a) inert when no mutant is
/// active — the mutated assembly is observationally identical to pristine — and
/// (b) LIVE when selected: activating its id through the HOST's C# runtime copy (the
/// cross-language cell rendezvous) changes the observable result somewhere on a
/// boundary-covering input grid. Inert-at-baseline is the dangling-else incident class
/// at unit scale; catalogued-but-dead would be a phantom survivor in reports.
/// </summary>
public class ActivationTests
{
    private const string Calc = """
        namespace Probe

        module Calc =
            let add (a: int) (b: int) = a + b
            let big (x: int) = x > 10
            let both (a: bool) (b: bool) = a && b
            let divides (a: int) (b: int) = a % b = 0
            let mix (a: int) (b: int) (c: int) = a + b * c
        """;

    // Boundary-covering probe grid: every operator family has at least one grid point
    // where each of its mutants diverges (`%` -> `*` diverges at (4, 2); nested `+`/`*`
    // in mix both diverge at (1, 2, 3)).
    private static List<(string Method, object?[] Args)> Grid() =>
    [
        ("add", [1, 2]), ("add", [0, 0]), ("add", [-1, 3]), ("add", [2, 2]),
        ("big", [9]), ("big", [10]), ("big", [11]),
        ("both", [true, true]), ("both", [true, false]), ("both", [false, true]), ("both", [false, false]),
        ("divides", [4, 2]), ("divides", [5, 2]), ("divides", [3, 3]),
        ("mix", [1, 2, 3]), ("mix", [2, 3, 1]), ("mix", [0, 5, 2]),
    ];

    [Test]
    public async Task Every_injected_mutant_is_inert_at_baseline_and_live_when_selected()
    {
        var r = Snippets.Rewrite(Calc);
        // Seven sites — +, >, &&, %, =, and mix's + and * — but ten mutants: `>` carries the
        // {shift, negation} relational set, which the grid's 9/10/11 points separate, and
        // `&&` carries its two operand forcings (tranche 1 row 5), separated by the grid's
        // mixed true/false points.
        await Assert.That(r.Catalog.Count).IsEqualTo(10).Because(r.Dump());

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        object? Probe(System.Reflection.Assembly asm, (string Method, object?[] Args) p) =>
            Snippets.Call(asm, "Probe.Calc", p.Method, p.Args);

        // (a) Baseline parity, point by point.
        foreach (var p in Grid())
        {
            await Assert.That(Probe(mutated, p)).IsEqualTo(Probe(pristine, p)).Because(
                $"baseline divergence at {p.Method}({string.Join(", ", p.Args)}) — instrumentation changed inactive behaviour");
        }

        // (b) Every mutant is live: selecting its id (via the host's C# MutantContext —
        // the shared cells drive the F# copy inside the loaded assembly) flips at least
        // one grid point. Same loaded assembly throughout: activation is dynamic.
        foreach (var m in r.Catalog)
        {
            using var _ = new Activation(m.Id);
            var flipped = Grid().Any(p => !Equals(Probe(mutated, p), Probe(pristine, p)));
            await Assert.That(flipped).IsTrue().Because(
                $"mutant #{m.Id} (`{m.Symbol}` at {m.StartLine},{m.StartColumn}) never diverged — catalogued but dead:\n{r.Dump()}");
        }
    }

    [Test]
    public async Task Each_arm_of_a_Sel_chain_selects_its_own_replacement()
    {
        // The IsActive chain's failure mode is quiet: an off-by-one in arm order still compiles,
        // still stays inert at baseline, and every mutant still "diverges" — it just
        // diverges as the WRONG replacement, so the report names an operator the code never
        // ran. So pin each arm against an independently-computed oracle rather than against
        // "something changed". `sumLt` also puts a one-arm site INSIDE a three-arm chain:
        // the inner schema sits in the outer one's else arm (the outer arms copy it as
        // written), and must stay selectable from there.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Rel =
                let lt (a: int) (b: int) = a < b
                let sumLt (a: int) (b: int) (c: int) = a + b < c
            """);
        await Assert.That(r.Catalog.Count).IsEqualTo(5).Because(
            $"expected lt's two relational arms, plus sumLt's `+` and its own two:\n{r.Dump()}");

        var mutated = r.LoadMutated();
        (int A, int B)[] pairs = [(1, 2), (2, 2), (3, 2)];

        foreach (var m in r.Catalog.Where(m => m.MethodName == "lt"))
        {
            using var _ = new Activation(m.Id);
            foreach (var (a, b) in pairs)
            {
                bool expected = m.To switch
                {
                    "<=" => a <= b,
                    ">=" => a >= b,
                    _ => throw new InvalidOperationException($"unexpected replacement `{m.To}`"),
                };
                await Assert.That(Snippets.Call(mutated, "Probe.Rel", "lt", [a, b])).IsEqualTo(expected).Because(
                    $"arm #{m.Id} (`{m.Symbol}`) at ({a}, {b}) ran a different replacement:\n{r.Dump()}");
            }
        }

        foreach (var m in r.Catalog.Where(m => m.MethodName == "sumLt"))
        {
            using var _ = new Activation(m.Id);
            foreach (var (a, b) in pairs)
            {
                var (lhs, c) = m.Op == "+" ? (a - b, b) : (a + b, b);
                bool expected = m.To switch
                {
                    "-" => lhs < c,
                    "<=" => lhs <= c,
                    ">=" => lhs >= c,
                    _ => throw new InvalidOperationException($"unexpected replacement `{m.To}`"),
                };
                await Assert.That(Snippets.Call(mutated, "Probe.Rel", "sumLt", [a, b, c])).IsEqualTo(expected).Because(
                    $"arm #{m.Id} (`{m.Symbol}`) at ({a}, {b}, {c}) ran a different replacement:\n{r.Dump()}");
            }
        }

        // Dormant once more, after every arm has been selected and released.
        await Assert.That((bool?)Snippets.Call(mutated, "Probe.Rel", "lt", [2, 2])).IsFalse().Because(r.Dump());
        await Assert.That((bool?)Snippets.Call(mutated, "Probe.Rel", "sumLt", [1, 2, 2])).IsFalse().Because(r.Dump());
    }

    [Test]
    public async Task Coverage_is_recorded_through_the_shared_cells()
    {
        // The schemata call IsActive on every evaluation; with Recording on (set through the
        // host's C# copy) the F# copy inside the snippet assembly must land hits in the
        // SAME coverage map the host reads — this is exactly the baseline coverage pass
        // the orchestrator runs, at unit scale.
        var r = Snippets.Rewrite(Calc);
        var mutated = r.LoadMutated();
        global::Mutato.MutantContext.ClearCoverage();
        global::Mutato.MutantContext.Recording = true;
        try
        {
            Snippets.Call(mutated, "Probe.Calc", "add", [1, 2]);
        }
        finally
        {
            global::Mutato.MutantContext.Recording = false;
        }

        var addMutant = r.Catalog.Single(m => m.MethodName == "add");
        await Assert.That(global::Mutato.MutantContext.Coverage.ContainsKey(addMutant.Id)).IsTrue().Because(
            $"no coverage recorded for add's mutant #{addMutant.Id}:\n{r.Dump()}");
        global::Mutato.MutantContext.ClearCoverage();
    }

    [Test]
    public async Task A_test_that_reaches_a_mutant_only_off_its_flow_is_marked_until_it_reaches_it_on_it()
    {
        var r = Snippets.Rewrite(Calc);
        var mutated = r.LoadMutated();
        var id = r.Catalog.Single(m => m.MethodName == "add").Id;

        void Add() => Snippets.Call(mutated, "Probe.Calc", "add", [1, 2]);

        global::Mutato.MutantContext.ClearCoverage();
        global::Mutato.MutantContext.Recording = true;
        try
        {
            // Off the test's flow: nothing on this one names a test, but the host is running A.
            global::Mutato.MutantContext.RunningTest = "A";
            Add();
            await Assert.That(global::Mutato.MutantContext.Coverage[id]).IsEquivalentTo(new[] { "A", "~", "~A" })
                .Because(r.Dump());

            global::Mutato.MutantContext.CurrentTest.Value = "A";
            Add();
            await Assert.That(global::Mutato.MutantContext.Coverage[id]).IsEquivalentTo(new[] { "A", "~" });

            global::Mutato.MutantContext.CurrentTest.Value = null!;
            Add();
            await Assert.That(global::Mutato.MutantContext.Coverage[id]).IsEquivalentTo(new[] { "A", "~" });
        }
        finally
        {
            global::Mutato.MutantContext.CurrentTest.Value = null!;
            global::Mutato.MutantContext.RunningTest = null!;
            global::Mutato.MutantContext.Recording = false;
            global::Mutato.MutantContext.ClearCoverage();
        }
    }

    [Test]
    public async Task The_active_mutants_ticks_are_counted_through_the_shared_cells()
    {
        // The spin watch reads, through the host's C# copy, how fast the active mutant's own code runs: the F#
        // copy inside the snippet must tick the same cell. Another mutant's point never ticks it.
        var r = Snippets.Rewrite(Calc);
        var mutated = r.LoadMutated();
        var addMutant = r.Catalog.First(m => m.MethodName == "add");
        using (new Activation(addMutant.Id))
        {
            var t0 = global::Mutato.MutantContext.MutantTicks;
            Snippets.Call(mutated, "Probe.Calc", "add", [1, 2]);
            Snippets.Call(mutated, "Probe.Calc", "add", [3, 4]);
            await Assert.That(global::Mutato.MutantContext.MutantTicks - t0).IsEqualTo(2L).Because(r.Dump());

            global::Mutato.MutantContext.ActiveId = addMutant.Id + 10_000;
            var t1 = global::Mutato.MutantContext.MutantTicks;
            Snippets.Call(mutated, "Probe.Calc", "add", [1, 2]);
            await Assert.That(global::Mutato.MutantContext.MutantTicks - t1).IsEqualTo(0L).Because(r.Dump());
        }
    }

    [Test]
    public async Task The_active_mutants_reach_is_recorded_through_the_shared_cells()
    {
        // The unreached recheck reads, through the host's C# copy, whether the active mutant's own IsActive ran:
        // the F# copy inside the snippet must set the same cells, or every F# survivor would read as untested.
        var r = Snippets.Rewrite(Calc);
        var mutated = r.LoadMutated();
        var addMutant = r.Catalog.Single(m => m.MethodName == "add");
        using (new Activation(addMutant.Id))
        {
            global::Mutato.MutantContext.BeginReach(perTest: true);
            await Assert.That(global::Mutato.MutantContext.ActiveReached).IsFalse();
            Snippets.Call(mutated, "Probe.Calc", "add", [1, 2]);
            await Assert.That(global::Mutato.MutantContext.ActiveReached).IsTrue().Because(r.Dump());
            await Assert.That(global::Mutato.MutantContext.ReachedTests()!.Count).IsEqualTo(1).Because(r.Dump());

            // Another mutant's point running is not this one's reach.
            global::Mutato.MutantContext.BeginReach(perTest: false);
            global::Mutato.MutantContext.ActiveId = addMutant.Id + 10_000;
            Snippets.Call(mutated, "Probe.Calc", "add", [1, 2]);
            await Assert.That(global::Mutato.MutantContext.ActiveReached).IsFalse().Because(r.Dump());
            await Assert.That(global::Mutato.MutantContext.ReachedTests()).IsNull();
        }
    }

    [Test]
    public async Task A_straggler_of_the_last_mutant_does_not_reach_the_next()
    {
        // A point of the last mutant still running on another thread can pass its active check just before the host
        // moves to the next mutant. When it gets on with recording its reach, the next mutant is active and its reach
        // was cleared: the straggler must record nothing there. Paused in that window by the test resolver it calls.
        var r = Snippets.Rewrite(Calc);
        var mutated = r.LoadMutated();
        var last = r.Catalog.Single(m => m.MethodName == "add");
        using var inWindow = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Thread? straggler = null;
        global::Mutato.MutantContext.CurrentTestResolver = () =>
        {
            if (Thread.CurrentThread != straggler)
            {
                return null!;
            }

            inWindow.Set();
            release.Wait();
            return "last";
        };
        try
        {
            using (new Activation(last.Id))
            {
                global::Mutato.MutantContext.BeginReach(perTest: true);
                straggler = new Thread(() => Snippets.Call(mutated, "Probe.Calc", "add", [1, 2]));
                straggler.Start();
                await Assert
                    .That(inWindow.Wait(TimeSpan.FromSeconds(10)))
                    .IsTrue()
                    .Because("the straggler never resolved its test");

                global::Mutato.MutantContext.ActiveId = 0;
                global::Mutato.MutantContext.ActiveId = last.Id + 10_000;
                global::Mutato.MutantContext.BeginReach(perTest: true);
                release.Set();
                straggler.Join();
                await Assert.That(global::Mutato.MutantContext.ActiveReached).IsFalse().Because(r.Dump());
                await Assert.That(global::Mutato.MutantContext.ReachedTests()!.Count).IsEqualTo(0).Because(r.Dump());
            }
        }
        finally
        {
            release.Set();
            global::Mutato.MutantContext.CurrentTestResolver = null!;
        }
    }

    [Test]
    public async Task The_injected_runtime_reads_the_shared_cells_only_under_their_lock()
    {
        // Every runtime copy in the process shares one Dictionary of cells. A copy that reads it with no lock while
        // another copy adds to it (a resize) can miss a key, and an F# module that throws in its initializer fails every
        // test that reaches the target. So the F# copy's initializer touches the dictionary only under the rendezvous
        // lock. Watched through the dictionary's comparer, which every lookup calls: the cells here are the same
        // objects the host's copy already holds, in a dictionary that notes each lookup made without the lock.
        var r = Snippets.Rewrite(Calc);
        var mutated = r.LoadMutated();
        const string Key = "Mutato.MutantState.v2";
        var rendezvous = string.Intern(Key);
        _ = global::Mutato.MutantContext.ActiveId;
        var watch = new LockWatch(rendezvous, Thread.CurrentThread);
        Dictionary<string, object> shared;
        lock (rendezvous)
        {
            shared = (Dictionary<string, object>)AppDomain.CurrentDomain.GetData(Key)!;
            AppDomain.CurrentDomain.SetData(Key, new Dictionary<string, object>(shared, watch));
        }

        try
        {
            // The module's first use runs its initializer, on this thread.
            Snippets.Call(mutated, "Probe.Calc", "add", [1, 2]);
        }
        finally
        {
            lock (rendezvous)
            {
                AppDomain.CurrentDomain.SetData(Key, shared);
            }
        }

        await Assert.That(watch.Lookups).IsGreaterThan(0);
        await Assert.That(watch.Unlocked).IsEmpty();
    }

    /// <summary>A comparer that notes each key looked up on <paramref name="watched"/> without the lock held.</summary>
    private sealed class LockWatch(object rendezvous, Thread watched) : IEqualityComparer<string>
    {
        public List<string> Unlocked
        {
            get;
        } = [];

        public int Lookups
        {
            get; private set;
        }

        public bool Equals(string? x, string? y)
        {
            Note(x);
            return string.Equals(x, y, StringComparison.Ordinal);
        }

        public int GetHashCode(string key)
        {
            Note(key);
            return StringComparer.Ordinal.GetHashCode(key);
        }

        private void Note(string? key)
        {
            if (Thread.CurrentThread != watched)
            {
                return;
            }

            Lookups++;
            if (!Monitor.IsEntered(rendezvous))
            {
                Unlocked.Add(key ?? "(null)");
            }
        }
    }

    [Test]
    public async Task Every_mutant_inside_a_lambda_is_live()
    {
        // The duplicate-candidate regression at its observable end: before the
        // SynExpr.Lambda `parsedData` fix, each of these sites was catalogued twice and
        // the first copy could never diverge from pristine. This is the "catalogued but
        // dead" assertion aimed squarely at lambda bodies.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Lam =
                let scaled (xs: int[]) = xs |> Array.map (fun x -> x + 1) |> Array.sum
                let inRange (xs: int[]) = xs |> Array.filter (fun x -> x > 0 && x < 10) |> Array.map string |> String.concat ","
            """);
        // Four operator sites — +, >, &&, < — six mutants once the two comparisons carry
        // their {shift, negation} pairs, plus `&&`'s two operand forcings, plus `inRange`'s
        // `xs |> Array.filter …` stage removal (tranche 2's row 11), plus the `","`
        // separator the String operator takes.
        await Assert.That(r.Catalog.Count(m => m.Category != "String")).IsEqualTo(9).Because(r.Dump());
        await Assert.That(r.Catalog.Count).IsEqualTo(10).Because(r.Dump());

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();
        // The array carries BOTH comparison boundaries (0 for `x > 0`, 10 for `x < 10`):
        // a relational set's boundary-shift arm diverges only at equality, so a grid
        // without the boundary point cannot separate it from the original. `inRange`
        // returns the SELECTED ELEMENTS rather than their count on purpose — a count
        // collapses distinct predicates onto the same answer, and `x >= 10` happens to
        // select exactly as many elements here as `x < 10` does.
        (string Method, object?[] Args)[] grid =
        [
            ("scaled", [new[] { 1, 2, 3 }]),
            ("inRange", [new[] { -1, 0, 5, 10, 20, 7 }]),
        ];

        object? Probe(System.Reflection.Assembly asm, (string Method, object?[] Args) p) =>
            Snippets.Call(asm, "Probe.Lam", p.Method, p.Args);

        foreach (var p in grid)
        {
            await Assert.That(Probe(mutated, p)).IsEqualTo(Probe(pristine, p)).Because(
                $"baseline divergence at {p.Method} — instrumentation changed inactive behaviour");
        }

        foreach (var m in r.Catalog)
        {
            using var _ = new Activation(m.Id);
            var flipped = grid.Any(p => !Equals(Probe(mutated, p), Probe(pristine, p)));
            await Assert.That(flipped).IsTrue().Because(
                $"mutant #{m.Id} (`{m.Symbol}` at {m.StartLine},{m.StartColumn}) never diverged — phantom:\n{r.Dump()}");
        }
    }

    [Test]
    public async Task Multi_line_condition_mutant_is_live_after_reindent()
    {
        // The FsToolkit regression shape: a while condition whose second line sits LEFT
        // of where the schemata `if` lands. Splicing it verbatim breaks the parse
        // (FS3122). The original fix collapsed branch copies onto one line (this test's
        // pre-M3 name, `..._after_collapse`); M3 re-indents them instead. Either way the
        // mutant must come out genuinely selectable, not merely compilable.
        var r = Snippets.Rewrite("""
            namespace Probe

            module Loop =
                let scanSteps (xs: int[]) =
                    let mutable found = -1
                    let mutable i = 0
                    let mutable steps = 0
                    while found < 0
                          && i < xs.Length do
                        steps <- steps + 1
                        if xs[i] < 0 then found <- i
                        i <- i + 1
                    steps
            """);
        var andMutant = r.Catalog.FirstOrDefault(m => m.Op == "&&");
        await Assert.That(andMutant).IsNotNull().Because($"multi-line && candidate was screened out:\n{r.Dump()}");

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();
        int[] input = [3, -7, 4];

        object? Steps(System.Reflection.Assembly asm) => Snippets.Call(asm, "Probe.Loop", "scanSteps", [input]);

        // Dormant: parity (pristine stops after the hit at index 1 — 2 iterations).
        await Assert.That(Steps(mutated)).IsEqualTo(Steps(pristine));
        // `&&` -> `||`: the early-exit condition no longer stops the loop, so it walks
        // the whole array — 3 iterations instead of 2.
        using var _ = new Activation(andMutant!.Id);
        await Assert.That(Steps(mutated)).IsNotEqualTo(Steps(pristine))
            .Because($"&& mutant #{andMutant.Id} did not diverge:\n{r.Dump()}");
    }
}
