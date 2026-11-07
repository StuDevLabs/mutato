using Mutato;
using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>
/// The in-process TUnit host (<c>--host tunit-runner</c>, the default for TUnit suites): drives TUnit's own framework session by
/// session (see Mutato.MtpDriver.TUnitSessionDriver), so every run goes through TUnit's real engine (hooks,
/// injection, data sources, skips, parallel constraints) without building an MTP application per run.
/// Discovery happens once per worker.
///
/// The driver loads in a test-rooted load context (see <see cref="IsolatedMtpHost"/>), so the suite's own
/// TUnit and MTP win the bind. It binds a few TUnit and MTP internals, checked when it is built; a suite
/// whose TUnit or MTP has moved them falls back to the MTP host.
///
/// Tests run one at a time by default, in mutato's fastest-first order kept across sessions whose measured
/// cost doubles, so a kill is found early and <c>RunningTestId</c> always names the running test. <c>MUTATO_TUNIT_PARALLEL=1</c>
/// runs mutant runs as one session with TUnit's own parallelism instead.
/// </summary>
internal sealed class TUnitRunnerHost : ITestHost
{
    private static readonly bool ParallelRuns = Environment.GetEnvironmentVariable("MUTATO_TUNIT_PARALLEL") == "1";

    private readonly IMutatoTUnitDriver driver;

    private TUnitRunnerHost(IMutatoTUnitDriver driver) => this.driver = driver;

    public static async Task<TUnitRunnerHost> CreateAsync(string testDll, string? testClass)
    {
        // Discovery runs data sources, so it can reach target code outside any test. Record it so that
        // what only it reaches counts as covered, under "*", as on the xUnit host.
        MutantContext.Recording = true;
        IMutatoTUnitDriver driver;
        try
        {
            driver = IsolatedMtpHost.CreateTUnitDriver(testDll);
            await driver.DiscoverAsync(testClass);
        }
        finally
        {
            MutantContext.Recording = false;
        }

        MutantContext.CurrentTestResolver = driver.BuildCurrentTestResolver();
        return new TUnitRunnerHost(driver);
    }

    public int TestCount => driver.TestCount;
    public bool CanRecheck => true;
    public bool FailFastMayDropFailure => false; // the observer records the failure before the run stops

    /// <summary>
    /// Finalizers a previous run left behind must not run under the next mutant, and objects it left
    /// must not linger until a collection lands mid-test. Most of a run's garbage is young, so a gen-1
    /// collection clears it; a full one runs when the heap has grown <see cref="FullCollectionGrowth"/>
    /// since the last, so what reaches gen 2 is still collected between runs. On the Kevlar fork this
    /// took the collection from about 10 ms to 4 ms per run, with a full one every 47 runs or so.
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
        await driver.RunTestsAsync([], failFast: false, sequential: true, sink, ct);
    }

    public async Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
        RunSink sink, CancellationToken ct)
    {
        var (cancelled, sawFailure) = await driver.RunTestsAsync(uids, failFast, sequential: !ParallelRuns, sink, ct);
        return new HostRunOutcome(CancelledOverride: cancelled ? true : null, FrameworkSawFailure: sawFailure);
    }
}
