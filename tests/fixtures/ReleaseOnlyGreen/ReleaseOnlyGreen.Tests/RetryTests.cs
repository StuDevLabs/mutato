using ReleaseOnlyGreen;

namespace ReleaseOnlyGreen.Tests;

// #389 — red in Debug, green in Release, by construction (see ../ReleaseOnlyGreen/Retry.cs).
public class RetryTests
{
    // Synchronous on purpose: an async test method would bring its own state machine into
    // the measured window. The first call is outside it — JIT, type init and the coverage
    // pass's first-touch recording are one-time costs, not the success path's.
    [Fact]
    public void Successful_call_allocates_nothing()
    {
        _ = Retry.RunAsync(1);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = Retry.RunAsync(1);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(result.IsCompletedSuccessfully);
        Assert.Equal(1, result.Result);
        Assert.Equal(0, allocated);
    }
}
