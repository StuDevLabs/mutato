using TUnitDirectSuppressedFlow;

namespace TUnitDirectSuppressedFlow.Tests;

public class SuppressedFlowTests
{
    private static Task<int> OffFlow(Func<int> work)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(work);
        }
    }

    [Test]
    public async Task Pinned_value_computed_off_the_flow()
    {
        await Assert.That(await OffFlow(() => Pool.Pinned(1))).IsEqualTo(2);
    }

    [Test]
    public async Task Unpinned_value_computed_off_the_flow()
    {
        _ = await OffFlow(() => Pool.Unpinned(3));
        _ = await OffFlow(() => Pool.Shared(3));
    }

    [Test]
    public async Task Shared_value_computed_on_the_flow()
    {
        await Assert.That(Pool.Shared(9)).IsEqualTo(2);
    }
}
