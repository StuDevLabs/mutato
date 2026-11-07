using TUnit.Core;
using TUnitOlderLostFailure;

namespace TUnitOlderLostFailure.Tests;

// TUnit 1.66 reads the client info unguarded when it reports a failure. A host that registers none loses
// every failure: the stalled test below would vanish from the baseline, and the baseline read green.
public class SumsTests
{
    [Test]
    public async Task Add_pins_sum()
    {
        await Assert.That(Sums.Add(2, 3)).IsEqualTo(5);
    }

    [Test]
    public async Task Margin_waits_for_a_permit_that_never_comes()
    {
        await Assert.That(Sums.Margin(1)).IsNotEqualTo(int.MinValue);
        var permit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await permit.Task.WaitAsync(TimeSpan.FromMilliseconds(200));
        }
        catch (TimeoutException e)
        {
            throw new TimeoutException("Permit 1 stalled.", e);
        }
    }
}
