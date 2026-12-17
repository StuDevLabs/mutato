using StartupCoverage;

[assembly: AssemblyFixture(typeof(StartupCoverage.Tests.AppFixture))]

namespace StartupCoverage.Tests;

// The ASP.NET-integration shape reduced to its skeleton: the target code runs while xunit builds
// an assembly fixture (WebApplicationFactory / TestServer host startup shared by the whole suite in
// the real world), where no test case is running and no class's tests share it alone — so its
// coverage lands on the "*" process sentinel instead of a test uid.
public sealed class AppFixture
{
    public int Answer { get; } = Startup.BuildAnswer(21, 21);
    public int Retries { get; } = Startup.Retries(3);
    public int Doubled { get; } = Startup.Doubled(1);
    public int Limit { get; } = Startup.Limit(1);
    public int Margin { get; } = Startup.Margin(1);
}

public class StartupTests
{
    private readonly AppFixture _app;

    public StartupTests(AppFixture app) => _app = app;

    // Pins the startup-computed Answer: a full-suite run with the BuildAnswer '+' -> '-'
    // mutant active fails here — but ONLY if that run actually re-executes startup
    // (a fresh process), which is what the cold reroute guarantees.
    [Fact]
    public void Answer_is_42() => Assert.Equal(42, _app.Answer);

    // Touches Retries without pinning its value — no Retries mutant can fail this.
    [Fact]
    public void Retries_is_initialized() => Assert.True(_app.Retries != int.MinValue);

    // Named coverage for the mutants that also run at startup. Only Doubled's value is pinned here.
    [Fact]
    public void Doubled_is_pinned() => Assert.Equal(6, Startup.Doubled(3));

    [Fact]
    public void Limit_and_margin_are_callable()
    {
        Assert.True(Startup.Limit(1) != int.MinValue);
        Assert.True(Startup.Margin(1) != int.MinValue);
    }

    // Pins Limit's startup value, never calling it: only a fresh process can fail this.
    [Fact]
    public void Startup_limit_is_11() => Assert.Equal(11, _app.Limit);
}
