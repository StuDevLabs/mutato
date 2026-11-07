using TUnit.Core;
using TUnitSerialRedBaseline;

namespace TUnitSerialRedBaseline.Tests;

// The two tests only pass when they run at the same time: each waits for the other at a barrier. Red
// when tests run one at a time (the in-process TUnit host's coverage pass), green on MTP, where TUnit
// runs them in parallel: the shape of a suite that depends on parallel timing.
public class SumsTests
{
    private static readonly Barrier Both = new(2);

    [Test]
    public async Task Add_pins_sum_while_its_partner_runs()
    {
        await Assert.That(Both.SignalAndWait(TimeSpan.FromSeconds(5))).IsTrue();
        await Assert.That(Sums.Add(2, 3)).IsEqualTo(5);
    }

    [Test]
    public async Task Margin_stays_in_range_while_its_partner_runs()
    {
        await Assert.That(Both.SignalAndWait(TimeSpan.FromSeconds(5))).IsTrue();
        await Assert.That(Sums.Margin(1)).IsNotEqualTo(int.MinValue);
    }
}
