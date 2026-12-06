using SlowClassFixture;

namespace SlowClassFixture.Tests;

/// <summary>Stands in for a Testcontainers fixture: seconds of set-up before any test of the class starts, and no
/// test result while it runs. SLOW_FIXTURE_MS sets the delay (default 4 s). With SLOW_FIXTURE_COUNT_FILE and
/// SLOW_FIXTURE_HANG_AFTER, every construction after the first n never finishes: set-up that can't start in a warm
/// lane at all.</summary>
public sealed class SlowFixture : IAsyncLifetime
{
    public async ValueTask InitializeAsync()
    {
        var delay = int.TryParse(Environment.GetEnvironmentVariable("SLOW_FIXTURE_MS"), out var ms) ? ms : 4_000;
        if (Environment.GetEnvironmentVariable("SLOW_FIXTURE_COUNT_FILE") is { Length: > 0 } countFile
            && int.TryParse(Environment.GetEnvironmentVariable("SLOW_FIXTURE_HANG_AFTER"), out var after))
        {
            File.AppendAllText(countFile, "x");
            if (File.ReadAllText(countFile).Length > after)
            {
                delay = Timeout.Infinite;
            }
        }

        await Task.Delay(delay);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public class SlowTests(SlowFixture fixture) : IClassFixture<SlowFixture>
{
    [Fact]
    public void Add_pins_the_sum()
    {
        Assert.NotNull(fixture);
        Assert.Equal(5, Calc.Add(2, 3));
    }

    [Fact]
    public void Describe_runs_but_is_never_checked()
    {
        _ = Calc.Describe(7);
    }
}

/// <summary>Many quick cases beside the slow class, so the coverage pass spreads the fixture's set-up thin over the
/// suite and the slow class's mutants get the smallest budgets: the case where the set-up alone outlasts them. They
/// also cover Add, without killing its mutants (adding 0), so a run of Add's tests starts one at once and then waits
/// seconds on the slow class's fixture, as EntityFramework.Exceptions' SQLite tests ran beside its containers.</summary>
public class FastTests
{
    public static TheoryData<int> Rows => new(Enumerable.Range(0, 40));

    [Theory]
    [MemberData(nameof(Rows))]
    public void Row_is_quick(int row) => Assert.Equal(row, Calc.Add(row, 0));
}

/// <summary>Echo's only test, in a class of its own with no fixture: the first test of each of Echo's runs.</summary>
public class EchoTests
{
    [Fact]
    public void Echo_returns_its_input() => Assert.Equal(3, Calc.Echo(3));
}
