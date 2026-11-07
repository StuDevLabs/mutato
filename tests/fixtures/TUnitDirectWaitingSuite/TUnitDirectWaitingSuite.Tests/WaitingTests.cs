using TUnitDirectWaitingSuite;

namespace TUnitDirectWaitingSuite.Tests;

public class WaitingTests
{
    // Waits on a real delay, as Kevlar's handler-rotation tests do: the suite keeps a core well under
    // half busy, so the default lane count may grow past physical cores.
    [Test]
    public async Task Waits_before_the_next_attempt()
    {
        await Task.Delay(1000);
        await Assert.That(Retry.Next(1)).IsEqualTo(2);
    }
}
