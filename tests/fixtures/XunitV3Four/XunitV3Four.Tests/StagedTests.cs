using Xunit.Sdk;
using Xunit.v3;
using XunitV3Four;

namespace XunitV3Four.Tests;

public sealed class AlphaMethodOrderer : ITestMethodOrderer
{
    public IReadOnlyCollection<TTestMethod> OrderTestMethods<TTestMethod>(IReadOnlyCollection<TTestMethod> testMethods)
        where TTestMethod : notnull, ITestMethod =>
        [.. testMethods.OrderBy(m => m.MethodName, StringComparer.Ordinal)];
}

public sealed class OrderedFixture
{
    public bool Prepared;
}

// B_Check is much faster than A_Prepare, so fastest-first ordering puts B_Check before A_Prepare.
// Because this class declares [TestMethodOrderer] and IClassFixture, staged execution must keep both
// cases together so A_Prepare still runs first and sets fixture.Prepared.
[TestMethodOrderer(typeof(AlphaMethodOrderer))]
public class OrderedFixtureTests(OrderedFixture fixture) : IClassFixture<OrderedFixture>
{
    [Fact]
    public void A_Prepare()
    {
        Thread.Sleep(40);
        fixture.Prepared = true;
        Assert.True(Staged.OrderedUnchecked(1) != int.MinValue);
        Assert.True(Staged.OrderedResult(1) != int.MinValue);
    }

    [Fact]
    public void B_Check()
    {
        Assert.True(fixture.Prepared);
        Assert.True(Staged.OrderedUnchecked(1) != int.MinValue);
        Assert.Equal(4, Staged.OrderedResult(2));
    }
}

public class FastKillerTests
{
    [Fact]
    public void Fast_kills() => Assert.Equal(9, Staged.FastPath(3));
}

public class SlowSiblingTests
{
    [Fact]
    public void Slow_also_covers()
    {
        Thread.Sleep(250);
        Assert.Equal(9, Staged.FastPath(3));
    }
}
