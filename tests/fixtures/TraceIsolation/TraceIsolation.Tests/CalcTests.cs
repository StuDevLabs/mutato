using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using TraceIsolation;

namespace TraceIsolation.Tests;

public class CalcTests
{
    [Fact]
    public void Add_is_pinned() => Assert.Equal(5, Calc.Add(2, 3));

    [Fact]
    public void Base_is_pinned() => Assert.Equal(15, Calc.Base);

    [Fact]
    public void Unpinned_runs() => Assert.True(Calc.Unpinned(1) != int.MinValue);
}

// A suite is free to listen to everything: TUnit's engine does, and so do tests of instrumented libraries.
// A test process must have nothing of a run trace for them to see, or tracing would change what they measure.
public class IsolationTests
{
    [Fact]
    public void A_catch_all_listener_sees_nothing_of_the_trace()
    {
        var sources = new ConcurrentBag<string>();
        using var activities = new ActivityListener
        {
            ShouldListenTo = source =>
            {
                sources.Add(source.Name);
                return true;
            },
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(activities);

        var meters = new ConcurrentBag<string>();
        using var instruments = new MeterListener
        {
            InstrumentPublished = (instrument, _) => meters.Add(instrument.Meter.Name),
        };
        instruments.Start();

        Assert.DoesNotContain("Mutato", sources);
        Assert.DoesNotContain("Mutato", meters);
        Assert.False(Activity.Current?.OperationName.StartsWith("mutato.", StringComparison.Ordinal) ?? false);
    }

    [Theory]
    [InlineData("MUTATO_TRACE")]
    [InlineData("MUTATO_VERDICT_LOG")]
    [InlineData("MUTATO_TRACE_BUILD_DIR")]
    public void The_trace_is_not_in_the_environment(string variable) =>
        Assert.Null(Environment.GetEnvironmentVariable(variable));
}
