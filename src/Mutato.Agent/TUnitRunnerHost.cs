using Mutato;
using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>
/// The in-process TUnit host (<c>--host tunit</c>, the default for TUnit suites): drives TUnit's own framework session by
/// session (see Mutato.MtpDriver.TUnitSessionDriver), so every run goes through TUnit's real engine (hooks,
/// injection, data sources, skips, parallel constraints) without building an MTP application per run.
/// Discovery happens once per worker.
///
/// The driver binds the suite's own TUnit and MTP (see <see cref="IsolatedMtpHost"/>). It binds a few TUnit and MTP internals, checked when it is built; a suite
/// whose TUnit or MTP has moved them falls back to the MTP host.
///
/// Tests run one at a time, in mutato's fastest-first order kept across sessions whose measured
/// cost doubles, so a kill is found early and the running test is known for the whole process.
/// </summary>
internal sealed class TUnitRunnerHost : ITestHost
{
    private readonly IMutatoTUnitDriver driver;

    private TUnitRunnerHost(IMutatoTUnitDriver driver, SetUpDeclarations? setUp)
    {
        this.driver = driver;
        SetUpInFirstTest = setUp;
        // Names the running test for the whole process while TUnit reports exactly one test in progress, so a hit on
        // code the test's async flow doesn't reach (a pool thread under ExecutionContext.SuppressFlow) is attributed to
        // it as an off-flow hit, as on the direct host.
        driver.PublishRunningTest(id => MutantContext.RunningTest = id);
    }

    public static async Task<TUnitRunnerHost> CreateAsync(string testDll, TestSelection? selection)
    {
        // Discovery runs data sources, so it can reach target code outside any test. Record it so that
        // what only it reaches counts as covered, under "*", as on the xUnit host.
        MutantContext.Recording = true;
        IMutatoTUnitDriver driver;
        try
        {
            driver = IsolatedMtpHost.CreateTUnitDriver(testDll);
            await driver.DiscoverAsync(selection is null ? null : selection.Matches);
        }
        finally
        {
            MutantContext.Recording = false;
        }

        MutantContext.CurrentTestResolver = driver.BuildCurrentTestResolver();
        MutantContext.AsyncFlow = true;
        return new TUnitRunnerHost(driver, SetUpDeclarations.Read(testDll));
    }

    public int TestCount => driver.TestCount;
    public bool CanRecheck => true;
    public bool FailFastMayDropFailure => false; // the observer records the failure before the run stops

    // TUnit runs class and assembly hooks inside the first test that needs them.
    public SetUpDeclarations? SetUpInFirstTest
    {
        get;
    }

    /// <summary>
    /// Finalizers a previous run left behind must not run under the next mutant, and objects it left
    /// must not linger until a collection lands mid-test. Most of a run's garbage is young, so a gen-1
    /// collection clears it; a full one runs when the heap has grown <see cref="FullCollectionGrowth"/>
    /// since the last, so what reaches gen 2 is still collected between runs.
    /// </summary>
    public void PrepareRun()
    {
        if (GC.GetTotalMemory(forceFullCollection: false) - heapAfterFullCollection > FullCollectionGrowth)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            heapAfterFullCollection = GC.GetTotalMemory(forceFullCollection: false);
        }
        else
        {
            GC.Collect(1, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }
    }

    private const long FullCollectionGrowth = 32L << 20;

    // Zero, so the first run collects fully.
    private long heapAfterFullCollection;

    public async Task RunAllAsync(RunSink sink, CancellationToken ct)
    {
        PrepareRun();
        await driver.RunTestsAsync([], failFast: false, sink, ct);
    }

    public async Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
        RunSink sink, CancellationToken ct)
    {
        var (cancelled, sawFailure) = await driver.RunTestsAsync(uids, failFast, sink, ct);
        return new HostRunOutcome(CancelledOverride: cancelled ? true : null, FrameworkSawFailure: sawFailure);
    }
}
