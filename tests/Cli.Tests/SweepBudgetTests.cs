using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The warm phase's budget arithmetic, previously observable only as a timing flake in E2E
/// runs (see the coop-timeout CI flake: a runner stall tripping the 1s per-test floor). The
/// invariants pinned here are the ones the sweep's honesty depends on: the total budget sums
/// covering-test baselines, the inactivity window tracks only the SLOWEST covering test (so a
/// 200-covering-test mutant keeps a big total budget while a hang inside it still dies fast),
/// and the envelope ceiling is 0 — guard off — when no test reported a magnitude.
/// </summary>
public class SweepBudgetTests
{
    private static SweepBudget Budget(Dictionary<string, double>? caseMs = null,
        Dictionary<string, double>? caseEnvelope = null, int timeoutSec = 10) =>
        new(caseMs ?? new(), caseEnvelope ?? new(), timeoutSec);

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
        // What the drift watch (#297) compares a rerun's real cost against. It is the SAME sum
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
    public async Task Adaptive_budget_floors_fast_tests_and_ceilings_at_timeout()
    {
        var b = Budget(new() { ["fast"] = 10, ["slow"] = 60_000 });
        // 4×10 = 40ms → the 1500ms floor; a test with no baseline at all gets the same.
        await Assert.That(b.AdaptiveMs(["fast"])).IsEqualTo(1500);
        await Assert.That(b.AdaptiveMs(["never-measured"])).IsEqualTo(1500);
        // 4×60s → clamped to --timeout (10s).
        await Assert.That(b.AdaptiveMs(["slow"])).IsEqualTo(10_000);
    }

    [Test]
    public async Task Inactivity_window_tracks_the_slowest_test_not_the_count()
    {
        // 200 covering tests of 100ms each: the total budget is count-driven (4×20s → the
        // 10s ceiling) but a hang is SILENCE, so the window only needs the slowest single
        // test — 4×100 + 500 slack = 900 → the 1500ms floor. This is the property that
        // kills a hang in ~1.5s inside a mutant whose total budget is 10s.
        var many = Enumerable.Range(0, 200).Select(i => $"t{i}").ToArray();
        var b = Budget(many.ToDictionary(t => t, _ => 100.0));
        await Assert.That(b.AdaptiveMs(many)).IsEqualTo(10_000);
        await Assert.That(b.InactivityMs(many)).IsEqualTo(1500);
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
}
