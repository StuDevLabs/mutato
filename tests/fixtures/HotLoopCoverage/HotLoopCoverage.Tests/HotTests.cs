using HotLoopCoverage;

namespace HotLoopCoverage.Tests;

// Each test hammers the single mutation point from two threads at once (~4M hits per
// test, ~8M per suite pass) — a canary bound on coverage-recording overhead. (Don't
// raise the thread count: at 8 threads even the memoized path pays ~26s in per-hit
// test attribution — a known engine perf ceiling, not a fixture regression target.)
public class HotTests
{
    [Fact]
    public async Task Two_threads_hammer_concurrently()
    {
        var a = Task.Run(() => Hot.Hammer(2_000_000));
        var b = Task.Run(() => Hot.Hammer(2_000_000));
        Assert.Equal(2_000_000, await a);
        Assert.Equal(2_000_000, await b);
    }

    [Fact]
    public async Task Second_pass_hammers_again()
    {
        var a = Task.Run(() => Hot.Hammer(2_000_000));
        var b = Task.Run(() => Hot.Hammer(2_000_000));
        Assert.Equal(4_000_000, await a + await b);
    }
}
