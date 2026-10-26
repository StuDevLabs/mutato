namespace ReleaseOnlyGreen;

// #389 fixture: a suite that is only green in Release. Distilled from Dekaf's
// RetryHelperTests.DeadlineMode_SuccessfulCall_AllocatesNothing, which asserts that the
// ValueTask success path allocates nothing. In Release the compiler emits the async state
// machine as a STRUCT, and a synchronously-completing call never boxes it; in Debug it is
// a CLASS, allocated on every call. The test is correct for the target (its CI tests
// Release) and deterministically red under mutato's old hard-coded Debug build — the same
// shape as Kevlar's GC-lifetime test, where Debug extends a local's lifetime to the end of
// the method. See tests/Engine.Tests/ReleaseOnlyGreenTests.cs.
public static class Retry
{
    public static async ValueTask<int> RunAsync(int attempts)
    {
        for (var i = 0; i < attempts; i++)
        {
            var r = await Attempt(i);
            if (r > 0)
            {
                return r;
            }
        }
        return -1;
    }

    static ValueTask<int> Attempt(int i) => new(i + 1);
}
