using Mutato.Cli;

namespace Cli.Tests;

/// <summary>The warm watchdog's overstay rule: the per-test budget, and the parked overstay that ends a
/// floor-budget test early once its run's target code has sat parked in a guarded wait.</summary>
public class ParkedOverstayTests
{
    private const int Floor = SweepBudget.TestBudgetFloorMs;

    [Test]
    public async Task A_test_past_its_budget_has_overstayed_whatever_is_parked()
    {
        await Assert.That(WarmHostLoop.Overstayed(Floor + 1, Floor, parkedMs: 0)).IsTrue();
        await Assert.That(WarmHostLoop.Overstayed(5001, 5000, parkedMs: 0, parkedRule: false)).IsTrue();
        await Assert.That(WarmHostLoop.Overstayed(Floor, Floor, parkedMs: 0)).IsFalse();
    }

    [Test]
    public async Task A_floor_budget_test_parked_in_a_guarded_wait_overstays_early()
    {
        var ran = WarmHostLoop.ParkedOverstayMs + 1;
        await Assert.That(WarmHostLoop.Overstayed(ran, Floor, WarmHostLoop.ParkedForMs)).IsTrue();
        // Not parked long enough, not run long enough, or the rule off: the floor stands.
        await Assert.That(WarmHostLoop.Overstayed(ran, Floor, WarmHostLoop.ParkedForMs - 1)).IsFalse();
        await Assert.That(WarmHostLoop.Overstayed(WarmHostLoop.ParkedOverstayMs, Floor, Floor)).IsFalse();
        await Assert.That(WarmHostLoop.Overstayed(ran, Floor, Floor, parkedRule: false)).IsFalse();
    }

    [Test]
    public async Task With_tests_side_by_side_the_parked_rule_stands_down()
    {
        // The parked clock is the run's: with two cases in flight, the other one may be the one parked.
        var ran = WarmHostLoop.ParkedOverstayMs + 1;
        await Assert.That(WarmHostLoop.Overstayed(ran, Floor, Floor, inFlight: 2)).IsFalse();
        await Assert.That(WarmHostLoop.Overstayed(Floor + 1, Floor, 0, inFlight: 2)).IsTrue();
    }

    [Test]
    public async Task A_test_with_a_budget_above_the_floor_keeps_it_even_parked()
    {
        // Its baseline is long enough to set its own budget, and a parked wait may be how it spends it.
        await Assert.That(WarmHostLoop.Overstayed(Floor, Floor + 1, parkedMs: Floor)).IsFalse();
    }
}
