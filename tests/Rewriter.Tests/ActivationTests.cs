namespace Rewriter.Tests;

/// <summary>
/// The schemata wiring itself, verified per mutant: every catalogued mutant must be
/// (a) inert when no mutant is active — the mutated assembly is observationally
/// identical to pristine — and (b) LIVE when selected: activating its id changes the
/// observable result somewhere on a boundary-covering input grid. A mutant that is
/// catalogued but unreachable/unselectable would otherwise sit in every report as a
/// phantom survivor; a schema active at baseline breaks the suite's own tests.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class ActivationTests
{
    private const string Calc = """
        namespace Probe;

        public static class Calc
        {
            public static int Add(int a, int b) => a + b;
            public static bool Big(int x) => x > 10;
            public static string Tag(bool b) => b ? "yes" : "no";
            public static bool Both(bool a, bool b) => a && b;
        }
        """;

    // Boundary-covering probe grid: every operator family the snippet carries has at
    // least one grid point where each of its mutants diverges (e.g. `>` -> `>=`
    // diverges only AT x == 10; `+` -> `*` diverges at (1, 2) but not (2, 2)).
    private static List<(string Method, object?[] Args)> Grid() =>
    [
        ("Add", [1, 2]), ("Add", [0, 0]), ("Add", [-1, 3]), ("Add", [2, 2]),
        ("Big", [9]), ("Big", [10]), ("Big", [11]),
        ("Tag", [true]), ("Tag", [false]),
        ("Both", [true, true]), ("Both", [true, false]), ("Both", [false, true]), ("Both", [false, false]),
    ];

    [Test]
    public async Task Every_injected_mutant_is_inert_at_baseline_and_live_when_selected()
    {
        var r = Snippets.Rewrite(Calc);
        await Assert.That(r.Catalog).IsNotEmpty();
        await Snippets.AssertMutatedCompiles(r);

        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        object? Probe(System.Reflection.Assembly asm, (string Method, object?[] Args) p) =>
            Snippets.Call(asm, "Probe.Calc", p.Method, p.Args);

        // (a) Baseline parity, point by point: no schema may change behaviour with
        // ActiveId == 0 (the dangling-else incident class, at unit scale).
        foreach (var p in Grid())
        {
            await Assert.That(Probe(mutated, p)).IsEqualTo(Probe(pristine, p)).Because(
                $"baseline divergence at {p.Method}({string.Join(", ", p.Args)}) — instrumentation changed inactive behaviour");
        }

        // (b) Every mutant is live: selecting its id flips at least one grid point.
        foreach (var m in r.Catalog)
        {
            var live = Grid().Any(p =>
                !Equals(Activation.With(m.Id, () => Probe(mutated, p)), Probe(pristine, p)));
            await Assert.That(live).IsTrue().Because(
                $"mutant is catalogued but behaviourally dead on the probe grid (unreachable or not selectable):\n  {m}\ncatalog:\n{r.Dump()}");
        }
    }

    /// <summary>The unreached recheck asks whether the active mutant's own point ran: another mutant's point
    /// running isn't its reach, and nothing running before BeginReach is either.</summary>
    [Test]
    public async Task A_mutants_reach_is_its_own_point_running_while_it_is_active()
    {
        var r = Snippets.Rewrite(Calc);
        var mutated = r.LoadMutated();
        var addMutant = r.Catalog.First(m => m.MethodName == "Add");

        var reach = Activation.With(addMutant.Id, () =>
        {
            Snippets.Call(mutated, "Probe.Calc", "Add", [1, 2]);
            Mutato.MutantContext.BeginReach(perTest: true);
            var before = Mutato.MutantContext.ActiveReached;
            Snippets.Call(mutated, "Probe.Calc", "Big", [9]);
            var other = Mutato.MutantContext.ActiveReached;
            Snippets.Call(mutated, "Probe.Calc", "Add", [1, 2]);
            Snippets.Call(mutated, "Probe.Calc", "Add", [3, 4]);
            return (before, other, own: Mutato.MutantContext.ActiveReached,
                tests: Mutato.MutantContext.ReachedTests()?.Count);
        });
        await Assert.That(reach).IsEqualTo((false, false, true, (int?)1)).Because(r.Dump());

        // Not asked for per test: only whether it ran.
        var plain = Activation.With(addMutant.Id, () =>
        {
            Mutato.MutantContext.BeginReach(perTest: false);
            Snippets.Call(mutated, "Probe.Calc", "Add", [1, 2]);
            return (Mutato.MutantContext.ActiveReached, Mutato.MutantContext.ReachedTests());
        });
        await Assert.That(plain.ActiveReached).IsTrue();
        await Assert.That(plain.Item2).IsNull();

        // Past the hit cap the tests already seen are still reported, as some of the tests it ran in: the host reads a
        // passed test outside them as one that may not have run it, never the whole set as every test.
        var capped = Activation.With(addMutant.Id, () =>
        {
            Mutato.MutantContext.BeginReach(perTest: true);
            var under = Mutato.MutantContext.ReachCapped;
            for (var i = 0; i < Mutato.MutantContext.ReachHitCap; i++)
            {
                Snippets.Call(mutated, "Probe.Calc", "Add", [1, 2]);
            }
            return (under, over: Mutato.MutantContext.ReachCapped, tests: Mutato.MutantContext.ReachedTests()?.Count);
        });
        await Assert.That(capped).IsEqualTo((false, true, (int?)1)).Because(r.Dump());
    }

    /// <summary>The spin watch asks how fast the active mutant's own code runs: a tick each time its point runs,
    /// and one every 64th pass of a woven loop while a mutant is active. Another mutant's point never ticks it.</summary>
    [Test]
    public async Task The_active_mutants_own_point_and_every_64th_loop_pass_tick()
    {
        var r = Snippets.Rewrite(Calc);
        var mutated = r.LoadMutated();
        var addMutant = r.Catalog.First(m => m.MethodName == "Add");

        var ticks = Activation.With(addMutant.Id, () =>
        {
            var t0 = Mutato.MutantContext.MutantTicks;
            Snippets.Call(mutated, "Probe.Calc", "Add", [1, 2]);
            Snippets.Call(mutated, "Probe.Calc", "Add", [3, 4]);
            var own = Mutato.MutantContext.MutantTicks - t0;
            Snippets.Call(mutated, "Probe.Calc", "Big", [9]);
            var other = Mutato.MutantContext.MutantTicks - t0 - own;
            var t1 = Mutato.MutantContext.MutantTicks;
            for (long i = 1; i <= 128; i++)
            {
                Mutato.MutantContext.LoopStep(i);
            }
            return (own, other, loop: Mutato.MutantContext.MutantTicks - t1);
        });
        await Assert.That(ticks).IsEqualTo((2L, 0L, 2L)).Because(r.Dump());

        // No mutant active: the loop guard is inert and ticks nothing.
        var before = Mutato.MutantContext.MutantTicks;
        for (long i = 1; i <= 128; i++)
        {
            Mutato.MutantContext.LoopStep(i);
        }
        await Assert.That(Mutato.MutantContext.MutantTicks - before).IsEqualTo(0L);
    }

    /// <summary>Fuel is a unit every 64th woven loop pass, charged to the running test 16 units at a time, with or
    /// without a mutant active; a limit stops the test only while one is.</summary>
    [Test]
    public async Task Fuel_counts_per_test_and_its_limit_stops_only_a_mutant_run()
    {
        // A fresh thread each time: a thread carries its part-filled batch from one count to the next.
        static T OnFreshThread<T>(Func<T> body)
        {
            T result = default!;
            var t = new Thread(() => result = body());
            t.Start();
            t.Join();
            return result;
        }

        static void Loop(long passes)
        {
            for (long i = 1; i <= passes; i++)
            {
                Mutato.MutantContext.LoopStep(i);
            }
        }

        try
        {
            Mutato.MutantContext.FuelOn = true;
            Mutato.MutantContext.BeginFuel(null!);
            var baseline = OnFreshThread(() =>
            {
                Mutato.MutantContext.CurrentTest.Value = "T";
                Loop(64 * 32);
                return Mutato.MutantContext.FuelSnapshot().GetValueOrDefault("T");
            });
            await Assert.That(baseline).IsEqualTo(32L);

            // No mutant active, the limit is never enforced.
            Mutato.MutantContext.BeginFuel(new Dictionary<string, long> { ["T"] = 16 });
            var unmutated = OnFreshThread(() =>
            {
                Mutato.MutantContext.CurrentTest.Value = "T";
                Loop(64 * 32);
                return Mutato.MutantContext.FuelFiredCount;
            });
            await Assert.That(unmutated).IsEqualTo(0);

            Mutato.MutantContext.BeginFuel(new Dictionary<string, long> { ["T"] = 16 });
            var stopped = Activation.With(1, () => OnFreshThread(() =>
            {
                Mutato.MutantContext.CurrentTest.Value = "T";
                try
                {
                    Loop(64 * 32);
                    return (Threw: false, Test: (string?)null);
                }
                catch (Mutato.MutationFuelException)
                {
                    return (Threw: true, Test: Mutato.MutantContext.FuelFiredTest);
                }
            }));
            await Assert.That(stopped).IsEqualTo((true, (string?)"T"));
        }
        finally
        {
            Mutato.MutantContext.FuelOn = false;
            Mutato.MutantContext.BeginFuel(null!);
        }
    }

    [Test]
    public async Task Selecting_one_mutant_leaves_every_other_mutation_point_original()
    {
        // Cross-talk check: activating mutant A must not perturb an unrelated method's
        // behaviour — each IsActive(id) chain selects exactly its own id.
        var r = Snippets.Rewrite(Calc);
        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        var addMutant = r.Catalog.First(m => m.MethodName == "Add");
        foreach (var p in Grid().Where(p => p.Method != "Add"))
        {
            var under = Activation.With(addMutant.Id, () => Snippets.Call(mutated, "Probe.Calc", p.Method, p.Args));
            await Assert.That(under).IsEqualTo(Snippets.Call(pristine, "Probe.Calc", p.Method, p.Args)).Because(
                $"activating {addMutant} changed unrelated {p.Method}({string.Join(", ", p.Args)})");
        }
    }
}
