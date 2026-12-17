using System.Reflection;
using Xunit.Sdk;
using Xunit.v3;
using XunitV3FourFidelity;

[assembly: TestPipelineStartup(typeof(XunitV3FourFidelity.Tests.Startup))]
// One collection at a time, by name, so which test a run starts first is the same on every run.
[assembly: Parallelization(Mode = ParallelMode.None)]
[assembly: TestCollectionOrderer(typeof(XunitV3FourFidelity.Tests.ByName))]

namespace XunitV3FourFidelity.Tests;

public class ByName : ITestCollectionOrderer
{
    public IReadOnlyCollection<TTestCollection> OrderTestCollections<TTestCollection>(
        IReadOnlyCollection<TTestCollection> testCollections)
        where TTestCollection : notnull, ITestCollection =>
        [.. testCollections.OrderBy(c => c.TestCollectionDisplayName, StringComparer.Ordinal)];
}

public class Startup : ITestPipelineStartup
{
    public static bool Started;
    public static int Value;

    public ValueTask StartAsync(IMessageSink diagnosticMessageSink)
    {
        Started = true;
        Value = Rules.StartupValue();
        return default;
    }

    public ValueTask StopAsync() => default;
}

public class HostViewTests
{
    // Both pin the baseline: a host that skips either goes red before any mutant runs.
    [Fact]
    public void The_pipeline_startup_ran() => Assert.True(Startup.Started);

    [Fact]
    public void The_pipeline_startup_got_the_right_value() => Assert.Equal(11, Startup.Value);

    [Fact]
    public void The_entry_assembly_is_the_test_assembly() =>
        Assert.Equal(typeof(HostViewTests).Assembly, Assembly.GetEntryAssembly());

    [Fact]
    public void Touches_what_nothing_checks() => Assert.True(Rules.Unchecked(1) != int.MinValue);
}

public class RowTests
{
    [Theory]
    [InlineData(1, 2)]
    [InlineData(4, 8)]
    public void Twice(int x, int expected) => Assert.Equal(expected, Rules.Twice(x));
}

public sealed class TestCleanupTests : IDisposable
{
    [Fact]
    public void Body_always_passes() => Assert.True(Rules.TestCleanupBalance() != int.MinValue);

    public void Dispose()
    {
        if (Rules.TestCleanupBalance() != 5)
        {
            throw new InvalidOperationException("test cleanup failed");
        }
    }
}

public sealed class ClassCleanupFixture : IDisposable
{
    public void Dispose()
    {
        if (Rules.ClassCleanupBalance() != 7)
        {
            throw new InvalidOperationException("class cleanup failed");
        }
    }
}

// Runs before ClassCleanupTests and reaches what its fixture checks, without checking it: the run for that mutant starts
// here, so a failure in the fixture's cleanup must still be charged to ClassCleanupTests, whose run builds the fixture.
public class AlsoReachesClassCleanupTests
{
    [Fact]
    public void Reaches_it_without_checking() => Assert.True(Rules.ClassCleanupBalance() != int.MinValue);
}

public class ClassCleanupTests(ClassCleanupFixture fixture) : IClassFixture<ClassCleanupFixture>
{
    [Fact]
    public void Body_always_passes()
    {
        Assert.NotNull(fixture);
        Assert.True(Rules.ClassCleanupBalance() != int.MinValue);
    }
}
