using TUnitDirectLeftovers;

namespace TUnitDirectLeftovers.Tests;

public class SeriesTests
{
    private static readonly List<WeakReference> Tracked = [];

    // Fails while anything an earlier run tracked is still alive, as a suite does when it counts live
    // objects it holds weakly. Nothing here depends on the mutated value.
    [Test]
    public async Task Sees_only_its_own_series()
    {
        await Assert.That(Tracked.Count(t => t.IsAlive)).IsEqualTo(0);
        Tracked.Add(new WeakReference(new object()));
        _ = Series.Scale(1);
    }
}
