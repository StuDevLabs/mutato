using LeftoverWork.FSharp;
using Xunit.Sdk;
using Xunit.v3;

namespace LeftoverWork.Tests;

public class ByName : ITestCaseOrderer
{
    public IReadOnlyCollection<T> OrderTestCases<T>(IReadOnlyCollection<T> cases) where T : notnull, ITestCase =>
        cases.OrderBy(c => c.TestCaseDisplayName, StringComparer.Ordinal).ToList();
}

[TestCaseOrderer(typeof(ByName))]
public class LeftoverTests
{
    private static Task? s_refresher;
    private static int s_refreshes;

    // Work started here carries this test's execution context for as long as it runs.
    [Fact]
    public void A_starts_a_refresher_and_leaves_it_running() =>
        s_refresher ??= Task.Run(async () =>
        {
            while (true)
            {
                Prices.Of(1);
                Weights.ofQuantity(1);
                Interlocked.Increment(ref s_refreshes);
                await Task.Delay(1);
            }
        }, CancellationToken.None);

    [Fact]
    public async Task B_checks_what_the_refresher_also_calls()
    {
        // The refresher reaches both first. Not started when this test runs by itself.
        var seen = Volatile.Read(ref s_refreshes);
        while (s_refresher is { IsCompleted: false } && Volatile.Read(ref s_refreshes) < seen + 2)
        {
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        Assert.Equal(6, Prices.Of(2));
        Assert.Equal(6, Weights.ofQuantity(2));
    }
}
