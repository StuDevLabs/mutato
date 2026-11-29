using BuiltUpState;
using Xunit.Sdk;
using Xunit.v3;

// One pool for every test, so the tests run one at a time and by name: the last one reads what the others left.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
[assembly: TestCaseOrderer(typeof(BuiltUpState.Tests.ByName))]

namespace BuiltUpState.Tests;

public class PoolTests
{
    // Unmark's covering tests, which pin nothing: its mutant survives in the lane and leaves its marks there. They
    // sleep so that its budget (4x their measured time, at least 1.5 s) is clearly the longest: it runs first.
    [Fact]
    public void Mark_once()
    {
        Thread.Sleep(250);
        Pool.Mark(1);
    }

    [Fact]
    public void Mark_twice()
    {
        Thread.Sleep(250);
        Pool.Mark(2);
    }

    // Recycle's only covering test. It checks the marks, not the pool: the warm killer once Unmark's mutant left marks.
    [Fact]
    public void Recycle_leaves_no_marks()
    {
        Pool.Add(1);
        Pool.Recycle();
        Assert.Equal(0, Pool.Marks);
    }

    // Covers nothing mutated, and runs last: it fails once Recycle's mutant has left an item in the pool.
    [Fact]
    public void The_pool_is_empty_after_recycling() => Assert.Equal(0, Pool.Count);
}

public sealed class ByName : ITestCaseOrderer
{
    public IReadOnlyCollection<TTestCase> OrderTestCases<TTestCase>(IReadOnlyCollection<TTestCase> testCases)
        where TTestCase : notnull, ITestCase =>
        [.. testCases.OrderBy(t => t.TestMethodName, StringComparer.Ordinal)];
}
