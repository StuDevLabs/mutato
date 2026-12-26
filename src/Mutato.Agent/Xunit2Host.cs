using Mutato;
using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>
/// The in-process host for xUnit v2: discovers once through the suite's own <c>xunit.execution.dotnet.dll</c> and
/// runs selected cases directly in priority-ordered stages (<see cref="TestStagePlanner"/>), bypassing the VSTest
/// adapter. Execution is serial and each case is bracketed by <see cref="VsTestHost.Bracket"/> for exact coverage
/// attribution.
/// </summary>
internal sealed class Xunit2Host : ITestHost
{
    private readonly IMutatoXunit2Driver driver;

    private Xunit2Host(IMutatoXunit2Driver driver) => this.driver = driver;

    public static Xunit2Host Create(string testDll, TestSelection? selection)
    {
        // Discovery runs once per worker and enumerates theory data sources: record hits under "*" so a mutant in
        // static theory data owes a cold run, which discovers with the mutant active.
        MutantContext.Recording = true;
        IMutatoXunit2Driver driver;
        try
        {
            driver = Discover(testDll, selection);
        }
        finally
        {
            MutantContext.Recording = false;
        }

        WarmHostLoop.ExitIfNoCases(driver.TestCount, "xUnit v2 host", testDll, selection);
        MutantContext.CurrentTestResolver = VsTestHost.CurrentUidResolver;
        return new Xunit2Host(driver);
    }

    private static IMutatoXunit2Driver Discover(string testDll, TestSelection? selection)
    {
        var driver = IsolatedMtpHost.CreateXunit2Driver(testDll);
        driver.Discover(selection is null ? null : selection.Matches);
        return driver;
    }

    /// <summary>The cold one-shot on the same xUnit v2 driver: see <see cref="ColdOneShot"/>.</summary>
    public static async Task<int> RunCold(string testDll, TestSelection? selection, TimeProvider time)
    {
        ColdOneShot.Prepare();
        var driver = Discover(testDll, selection);
        if (driver.TestCount == 0)
        {
            return ColdVerdict.DiscoveryEmpty;
        }

        var host = new Xunit2Host(driver);
        return await ColdOneShot.RunAsync(
            driver.DisplayName,
            time,
            (sink, cts) =>
            {
                host.Run(null, sink, cts.Token, failFast: true, caseBudgets: null);
                return Task.FromResult(cts.IsCancellationRequested);
            });
    }

    public int TestCount => driver.TestCount;
    public bool CanRecheck => true;
    public bool FailFastMayDropFailure => false;

    public Task RunAllAsync(RunSink sink, CancellationToken ct)
    {
        driver.Run(null, new VsTestHost.Bracket(sink), CancellationToken.None, failFast: false, caseBudgets: null);
        return Task.CompletedTask;
    }

    public Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
        RunSink sink, CancellationToken ct) =>
        RunTestsAsync(uids, timeoutMs, failFast, sink, ct, caseBudgets: null);

    public Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
        RunSink sink, CancellationToken ct, IReadOnlyDictionary<string, int>? caseBudgets)
    {
        Run(uids, sink, ct, failFast, caseBudgets);
        return Task.FromResult(default(HostRunOutcome));
    }

    private void Run(IReadOnlyList<string>? uids, RunSink sink, CancellationToken ct,
        bool failFast, IReadOnlyDictionary<string, int>? caseBudgets)
    {
        using (ct.Register(() => MutantContext.ArmDeadline(1)))
        {
            driver.Run(uids, new VsTestHost.Bracket(sink), ct, failFast, caseBudgets);
        }
    }
}
