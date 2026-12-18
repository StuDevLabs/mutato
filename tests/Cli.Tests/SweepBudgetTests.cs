using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The warm phase's budget arithmetic, otherwise observable only as a timing flake in E2E
/// runs (a runner stall tripping the 1s per-test floor). The
/// invariants pinned here are the ones the sweep's honesty depends on: the total budget sums
/// covering-test baselines, the inactivity window tracks only the SLOWEST covering test (so a
/// 200-covering-test mutant keeps a big total budget while a hang inside it still dies fast),
/// and the envelope ceiling is 0 — guard off — when no test reported a magnitude.
/// </summary>
public class SweepBudgetTests
{
    private static SweepBudget Budget(Dictionary<string, double>? caseMs = null,
        Dictionary<string, double>? caseEnvelope = null, int timeoutSec = 10, double suiteWallMs = 0) =>
        new(caseMs ?? new(), caseEnvelope ?? new(), timeoutSec, suiteWallMs);

    /// <summary>A real suite (`--host vstest`), measured — every number here came off a
    /// real run, not off the design's arithmetic. The coverage pass walls at 950ms over 417
    /// measured cases summing 766.5ms, so per-test dispatch reads 0.44ms. The widest mutant is
    /// covered by 287 of those tests, whose baselines sum to 569ms.
    /// <para>
    /// <c>GiraffeObservedMs</c> is what a SURVIVING one of them RECORDS, and the run shape
    /// is part of the number: a DEFAULT run — 11 warm lanes on 12 cores, no external load —
    /// in which LPT dispatches the twelve widest mutants first, so eleven of them are their
    /// lane's cold opening `RUN` (the twelfth is dequeued by a lane that has already run one),
    /// and this mutant is one of the eleven. That is `~212ms steady × 3.26 (first RUN in a
    /// fresh lane) × 2.00 (11 lanes)`, not 1394ms of per-test cost; the same mutant at
    /// `--workers 1` costs 212ms. Kept anyway, because a budget has to cover what a mutant
    /// costs in the run shape users actually get — that is what the guard below asserts, and it
    /// is sound whatever produced the reading. Only Survived wide mutants are quoted: a Killed
    /// one bails at first failure (91–998ms across the Killed, against 962–1381ms across the
    /// Survived), so it says nothing about what a full covering set costs.
    /// </para></summary>
    private const int GiraffeSuiteCases = 417;
    private const double GiraffeSuiteSumMs = 766.5;
    private const double GiraffeSuiteWallMs = 950;
    private const int GiraffeCoveringTests = 287;
    private const double GiraffeSumBaselinesMs = 569;
    private const double GiraffeObservedMs = 1394;
    /// <summary>The model: the engine runs two <c>SemaphoreSlim(ProcessorCount−1)</c> gates at
    /// once (warm at <c>Orchestrator.cs:469</c>, cold at <c>:1095</c>), so 22 single-threaded
    /// processes share 12 cores — 1.83×. A mutant fabricates a coop-timeout when its utilisation
    /// × 1.83 crosses 100%, i.e. above ~55%. It predicted the observed victim set: the four rows
    /// that timed out sat at 62/61/61/60%.
    /// <para>
    /// The 1.83× is MARGINAL over <c>GiraffeObservedMs</c>, not double-counted with it: that
    /// reading comes from a warm-only default run at 11 lanes, and the run that fabricated was
    /// <c>--recheck</c>, where the cold lane's second gate doubles the process count. The
    /// 2.00× is a different comparison — 11 lanes against 1 — and is already inside the
    /// recorded number. Same order as the model, which it therefore does not refute.
    /// </para></summary>
    private const double FabricationLine = 0.55;

    private static Dictionary<string, double> GiraffeSuite(out string[] covering)
    {
        covering = Enumerable.Range(0, GiraffeCoveringTests).Select(i => $"cov{i}").ToArray();
        var rest = Enumerable.Range(0, GiraffeSuiteCases - GiraffeCoveringTests).Select(i => $"other{i}");
        return covering.ToDictionary(t => t, _ => GiraffeSumBaselinesMs / GiraffeCoveringTests)
            .Concat(rest.ToDictionary(t => t,
                _ => (GiraffeSuiteSumMs - GiraffeSumBaselinesMs) / (GiraffeSuiteCases - GiraffeCoveringTests)))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    [Test]
    public async Task Adaptive_budget_sums_covering_baselines_with_headroom()
    {
        // 4× (600 + 400) = 4000ms — between the 1.5s floor and the 10s ceiling.
        var b = Budget(new() { ["fast"] = 600, ["slow"] = 400 });
        await Assert.That(b.AdaptiveMs(["fast", "slow"])).IsEqualTo(4000);
    }

    [Test]
    public async Task Predicted_is_the_unscaled_term_the_budget_is_built_from()
    {
        // What the drift watch compares a rerun's real cost against. It is the SAME sum
        // AdaptiveMs scales by the headroom — un-clamped, so an instant mutant reads its honest
        // 20ms rather than the 1.5s floor the budget gives it.
        var b = Budget(new() { ["fast"] = 600, ["slow"] = 400, ["instant"] = 20 });
        await Assert.That(b.PredictedMs(["fast", "slow"])).IsEqualTo(1000);
        await Assert.That(b.PredictedMs(["instant"])).IsEqualTo(20);
        // No baseline at all sums to 0 — the budget arithmetic wants exactly that (it floors).
        await Assert.That(b.PredictedMs(["never-measured"])).IsEqualTo(0);
    }

    [Test]
    public async Task Try_predicted_separates_a_measured_zero_from_a_missing_baseline()
    {
        // The drift watch needs the distinction the budgets do not: sidecar timings are written
        // to one decimal, so a sub-0.05ms test reads back as a genuine 0.0. Folding that into
        // "unknown" would leave instant-test targets permanently unwatched.
        var b = Budget(new() { ["fast"] = 600, ["instant"] = 0.0 });
        await Assert.That(b.TryPredictedMs(["fast"], out var one)).IsTrue();
        await Assert.That(one).IsEqualTo(600);
        await Assert.That(b.TryPredictedMs(["instant"], out var zero)).IsTrue();
        await Assert.That(zero).IsEqualTo(0);
        // Missing, or missing from part of the set — a partial sum under-predicts, and reading
        // that shortfall as drift would recycle a healthy worker.
        await Assert.That(b.TryPredictedMs(["never-measured"], out _)).IsFalse();
        await Assert.That(b.TryPredictedMs(["fast", "never-measured"], out _)).IsFalse();
        await Assert.That(b.TryPredictedMs([], out _)).IsFalse();
    }

    [Test]
    public async Task Per_test_dispatch_is_what_the_suite_wall_holds_over_the_summed_cases()
    {
        // 4 tests, 100ms of measured case time, 500ms of wall: 400ms unattributed to any case,
        // which is 100ms a test of dispatch.
        var b = Budget(new() { ["a"] = 25, ["b"] = 25, ["c"] = 25, ["d"] = 25 }, suiteWallMs: 500);
        await Assert.That(b.PerTestMs).IsEqualTo(100);
        // And it scales with the SIZE of the covering set, which is the whole point: two tests
        // carry twice the dispatch of one. 50 + 2×100.
        await Assert.That(b.PredictedMs(["a", "b"])).IsEqualTo(250);
        await Assert.That(b.PredictedMs(["a"])).IsEqualTo(125);
    }

    [Test]
    public async Task Per_test_dispatch_is_zero_when_the_suite_wall_is_unknown_or_beaten()
    {
        // No wall measured (the default): the term vanishes, which is what every other test
        // in this file relies on.
        await Assert.That(Budget(new() { ["a"] = 25 }).PerTestMs).IsEqualTo(0);
        // A suite that ran its cases in PARALLEL can wall in less than their sum. There is no
        // dispatch cost to attribute, and a negative term would SHRINK budgets — the one
        // direction this must never move.
        await Assert.That(Budget(new() { ["a"] = 400, ["b"] = 400 }, suiteWallMs: 450).PerTestMs).IsEqualTo(0);
        // No cases at all: nothing to spread the wall over.
        await Assert.That(Budget(suiteWallMs: 5000).PerTestMs).IsEqualTo(0);
    }

    [Test]
    public async Task The_widest_Giraffe_mutant_drops_below_the_fabrication_line()
    {
        // A fabricated coop-timeout, pinned to a measured run. `Σ(per-test baselines)` has no term for
        // dispatching 287 tests, and against what the mutant actually records the nominal 4×
        // headroom is really 1394/2276 = 61% utilisation, which the cold lane's extra 1.83×
        // turns into 112%: a `Killed (cooperative timeout)` on a healthy mutant. (The 1394 is
        // not per-test cost — see the constants above. The budget still has to cover it.)
        var suite = GiraffeSuite(out var covering);
        // --timeout 30 so the ceiling is not what this measures: both budgets sit under the
        // default 10s ceiling anyway, but a clamp would silently answer the question.
        var b = Budget(suite, timeoutSec: 30, suiteWallMs: GiraffeSuiteWallMs);
        await Assert.That(b.PerTestMs).IsBetween(0.43, 0.45);

        // With no wall measured, the same mutant gets 4 × 569 = 2276ms: over the line.
        var preFix = Budget(suite, timeoutSec: 30);
        await Assert.That(preFix.AdaptiveMs(covering)).IsBetween(2275, 2276);
        await Assert.That(GiraffeObservedMs / preFix.AdaptiveMs(covering)).IsGreaterThan(FabricationLine);

        // THE GUARD: the same mutant, the same measured cost, under the line. 50% × 1.83 = 92%,
        // and the whole victim set of the measured `--recheck` run sat between 60% and 62%.
        double utilisation = GiraffeObservedMs / b.AdaptiveMs(covering);
        await Assert.That(utilisation).IsLessThan(FabricationLine)
            .Because($"a mutant costing {GiraffeObservedMs}ms quiet got a budget of {b.AdaptiveMs(covering)}ms — "
                + $"{utilisation:P0} utilisation, which 1.83× self-inflicted oversubscription reaches");
    }

    [Test]
    public async Task Only_the_summed_terms_carry_the_dispatch_cost()
    {
        // The n-scaling error was never in the per-TEST windows: InactivityMs watches the single
        // slowest covering test (a hang is silence, so it is size-independent by design) and
        // PerTestBudgets gives each test its own clock. Adding dispatch to either would slow a
        // hang's death without correcting anything — so neither moves.
        var suite = GiraffeSuite(out var covering);
        var b = Budget(suite, timeoutSec: 30, suiteWallMs: GiraffeSuiteWallMs);
        var flat = Budget(suite, timeoutSec: 30);
        await Assert.That(b.InactivityMs(covering)).IsEqualTo(flat.InactivityMs(covering));
        await Assert.That(b.PerTestBudgets(covering, 30_000)).IsEquivalentTo(flat.PerTestBudgets(covering, 30_000));
    }

    [Test]
    public async Task Adaptive_budget_floors_fast_tests_and_ceilings_at_timeout()
    {
        var b = Budget(new() { ["fast"] = 10, ["slow"] = 60_000 });
        // 4×10 = 40ms → the 1500ms floor; a test with no baseline at all gets the same.
        await Assert.That(b.AdaptiveMs(["fast"])).IsEqualTo(1500);
        await Assert.That(b.AdaptiveMs(["never-measured"])).IsEqualTo(1500);
        // 4×60s is over --timeout (10s), and the ceiling does NOT cut it: a budget below the
        // covering test's own measured cost kills every mutant it covers by timeout: deterministic
        // false kills under slow tests. --timeout bounds hangs among cheap tests.
        // The ceiling gives way to 2× the measured 60s, not to the full 4× headroom.
        await Assert.That(b.AdaptiveMs(["slow"])).IsEqualTo(120_000);
        await Assert.That(b.OverCeiling().Select(t => t.Uid)).IsEquivalentTo(new[] { "slow" });
    }

    [Test]
    public async Task Ceiling_still_trims_headroom_when_the_tests_fit_under_it()
    {
        // 3s of covering tests: 4× = 12s crosses the 10s ceiling, but 2× = 6s fits under it, so
        // --timeout still bounds the budget (3.3× headroom) and nothing is reported over it.
        var b = Budget(new() { ["a"] = 3000 });
        await Assert.That(b.AdaptiveMs(["a"])).IsEqualTo(10_000);
        await Assert.That(b.InactivityMs(["a"])).IsEqualTo(10_500);
        await Assert.That(b.OverCeiling()).IsEmpty();
    }

    [Test]
    public async Task Inactivity_window_tracks_the_slowest_test_not_the_count()
    {
        // 200 covering tests of 100ms each: the total budget is count-driven (the 10s ceiling
        // gives way to 2×20s = 40s — 10s would kill the unmutated covering set itself) but a hang
        // is SILENCE, so the window only needs the slowest single test — 4×100 + 500 slack = 900
        // → the 1500ms floor. This is the property that kills a hang in ~1.5s however large the
        // mutant's total budget is.
        var many = Enumerable.Range(0, 200).Select(i => $"t{i}").ToArray();
        var b = Budget(many.ToDictionary(t => t, _ => 100.0));
        await Assert.That(b.AdaptiveMs(many)).IsEqualTo(40_000);
        await Assert.That(b.InactivityMs(many)).IsEqualTo(1500);
    }

    [Test]
    public async Task Set_up_window_is_a_cold_run_of_the_whole_suite()
    {
        // The set-up before a warm run's first test rebuilds its class fixtures, which no test's baseline holds.
        // A 13.5 s coverage pass gives set-up a cold run's 4 × 13.5 + 5 s, not the 1.5 s inactivity floor.
        var b = new SweepBudget(new Dictionary<string, double> { ["a"] = 10 }, new Dictionary<string, double>(),
            timeoutSec: 10, suiteWallMs: 13_500);
        await Assert.That(b.SetupMs).IsEqualTo(ColdBudget.For(13_500).DeadlineMs);
        await Assert.That(b.SetupMs).IsEqualTo(59_000);
        await Assert.That(b.InactivityMs(["a"])).IsEqualTo(1500);
        // An unmeasured wall still gives the cold floor, never less than a run's own budget would.
        await Assert.That(Budget(new Dictionary<string, double> { ["a"] = 10 }).SetupMs).IsEqualTo(10_000);
    }

    [Test]
    public async Task Inactivity_window_scales_off_the_slowest_covering_test()
    {
        // max = 1000 → 4×1000 + 500 = 4500, regardless of the fast siblings.
        var b = Budget(new() { ["slow"] = 1000, ["fast"] = 10 });
        await Assert.That(b.InactivityMs(["slow", "fast"])).IsEqualTo(4500);
    }

    [Test]
    public async Task Envelope_ceiling_is_off_without_a_reported_magnitude()
    {
        // No covering test reported a baseline magnitude (no adapter installed): 0 = the
        // worker leaves the budget guard off — never a guessed ceiling.
        var b = Budget(caseEnvelope: new() { ["other"] = 100 });
        await Assert.That(b.EnvelopeCeiling(["uncovered-by-guard"])).IsEqualTo(0);
    }

    [Test]
    public async Task Envelope_ceiling_is_headroom_times_the_largest_magnitude_floored()
    {
        var b = Budget(caseEnvelope: new() { ["small"] = 2, ["big"] = 100 });
        // 8×2 = 16 → the floor of 50: small-magnitude tests still get headroom.
        await Assert.That(b.EnvelopeCeiling(["small"])).IsEqualTo(50);
        // 8×100 = 800, and the max wins over the small sibling. No upper cap: a legit
        // large magnitude must not be false-killed.
        await Assert.That(b.EnvelopeCeiling(["small", "big"])).IsEqualTo(800);
    }

    [Test]
    public async Task Per_test_budgets_travel_individually_and_cap_at_the_mutant_budget()
    {
        var b = Budget(new() { ["fast"] = 10, ["slow"] = 5000 });
        var tests = b.PerTestBudgets(["fast", "slow"], mutantBudgetMs: 8000);
        // fast: 4×10 + 500 = 540 → the 1000ms per-test floor; slow: 4×5000 + 500 = 20500
        // → capped at the mutant's own budget.
        await Assert.That(tests).IsEquivalentTo(new[] { (Uid: "fast", BudgetMs: 1000), (Uid: "slow", BudgetMs: 8000) });
    }

    [Test]
    public async Task A_named_overstay_is_measured_against_that_test_alone()
    {
        // The least margin over the covering set is the slow test's 4x, even when the fast one overstayed.
        var b = Budget(new() { ["fast"] = 50, ["slow"] = 2_000 });
        await Assert.That(b.TryOverstayOverrun(["fast", "slow"], 30_000, out var least)).IsTrue();
        await Assert.That(least).IsEqualTo(4);
        // The fast test's 1 s floor is 20x its 50 ms.
        await Assert.That(b.TryOverstayOverrunOf("fast", 30_000, out var fast)).IsTrue();
        await Assert.That(fast).IsEqualTo(20);
        await Assert.That(b.TryOverstayOverrunOf("slow", 30_000, out var slow)).IsTrue();
        await Assert.That(slow).IsEqualTo(4);
        await Assert.That(b.TryOverstayOverrunOf("unmeasured", 30_000, out _)).IsFalse();
    }

    /// <summary>MSTest and TUnit run class and assembly set-up inside whichever test needs it first, on that test's
    /// clock. Each test that may carry set-up gets the coverage pass's time for it on top of its own budget, a run
    /// gets each of its classes' set-up once plus the assembly's, and the silence window waits out the slowest.
    /// </summary>
    [Test]
    public async Task Set_up_a_test_may_carry_widens_its_budget_the_run_s_and_the_silence_window()
    {
        var caseMs = new Dictionary<string, double> { ["a"] = 10, ["b"] = 10, ["c"] = 10, ["x"] = 10 };
        var plain = Budget(caseMs);
        var setUp = new SetUpAllowance(
            new Dictionary<string, double> { ["Slow"] = 3000, ["Other"] = 500, [SetUpAllowance.Assembly] = 200 },
            new Dictionary<string, string> { ["a"] = "Slow", ["b"] = "Slow", ["c"] = "Other" });
        var budget = new SweepBudget(caseMs, new Dictionary<string, double>(), 10, setUp: setUp);
        string[] covering = ["a", "b", "c"];

        await Assert.That(budget.AdaptiveMs(covering)).IsEqualTo(plain.AdaptiveMs(covering) + 3000 + 500 + 200);
        await Assert.That(budget.InactivityMs(covering)).IsEqualTo(plain.InactivityMs(covering) + 3200);

        var tmo = budget.AdaptiveMs(covering);
        var plainTests = plain.PerTestBudgets(covering, tmo).ToDictionary(t => t.Uid, t => t.BudgetMs);
        var tests = budget.PerTestBudgets(covering, tmo).ToDictionary(t => t.Uid, t => t.BudgetMs);
        await Assert.That(tests["b"]).IsEqualTo(plainTests["b"] + 3200);
        await Assert.That(tests["c"]).IsEqualTo(plainTests["c"] + 700);

        // A test of no class with set-up still may carry the assembly's.
        await Assert.That(budget.PerTestBudgets(["x"], tmo).Single().BudgetMs)
            .IsEqualTo(plain.PerTestBudgets(["x"], tmo).Single().BudgetMs + 200);
    }

    [Test]
    public async Task Set_up_allowances_read_back_as_written()
    {
        var path = Path.Combine(Path.GetTempPath(), $"setup-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllLines(path, SetUpAllowance.Lines([
                (SetUpAllowance.Assembly, 200, []),
                ("Ns.Slow", 3000, ["a", "b"]),
            ]));

            var read = SetUpAllowance.Read(path);

            await Assert.That(read.TestMs("a")).IsEqualTo(3200);
            await Assert.That(read.TestMs("z")).IsEqualTo(200);
            await Assert.That(read.RunMs(["a", "b", "z"])).IsEqualTo(3200);
            await Assert.That(SetUpAllowance.Read(path + ".missing").RunMs(["a"])).IsEqualTo(0);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
