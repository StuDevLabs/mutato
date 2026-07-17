using StartupCoverage;

namespace StartupCoverage.Tests;

// The ASP.NET-integration shape reduced to its skeleton: the target code runs during
// class-fixture construction (WebApplicationFactory / TestServer host startup in the real
// world), where xunit has no current test case — so its coverage lands on the "*" process
// sentinel instead of a test uid.
public sealed class AppFixture
{
    public int Answer { get; } = Startup.BuildAnswer(21, 21);
    public int Retries { get; } = Startup.Retries(3);
}

public class StartupTests : IClassFixture<AppFixture>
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
}
