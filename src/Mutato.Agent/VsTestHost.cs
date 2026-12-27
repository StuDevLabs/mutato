using Mutato;
using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>
/// The warm host for VSTest-only suites (xUnit v2, older NUnit, classic MSTest, Expecto): the LAST-RESORT host,
/// auto-selected only when no other host can take the suite (see <see cref="TestHostRegistry"/>). Everything
/// ObjectModel-typed sits in Mutato.VsTestDriver, which binds the suite's own adapters and ObjectModel; this side keeps
/// the coverage plumbing. The VSTest ABI has no ambient "current test", so execution is serial and the current test is
/// a static cell the driver's CaseStarting/CaseFinished bracket. The adapter ABI is synchronous, so both entry points
/// run the tests on the calling thread and complete their Tasks synchronously: the warm loop preserves that thread.
/// </summary>
internal sealed class VsTestHost : ITestHost
{
    private readonly IMutatoVsTestDriver driver;

    private VsTestHost(IMutatoVsTestDriver driver, SetUpDeclarations? setUp = null)
    {
        this.driver = driver;
        SetUpInFirstTest = setUp;
    }

    // The currently executing test's uid, bracketed by CaseStarting/CaseFinished: valid only because execution is
    // serial. Read by MutantContext.CurrentTestResolver at Hit time.
    private static string? currentUid;

    // The uid is the same on every thread, so each change is a test boundary for the coverage memo: a hot loop then
    // resolves each mutant once per test, not once per hit.
    internal static void SetCurrentUid(string? uid)
    {
        Volatile.Write(ref currentUid, uid);
        MutantContext.TestChanged();
    }

    internal static Func<string?> CurrentUidResolver
    {
        get;
    } = () => Volatile.Read(ref currentUid);

    public static VsTestHost Create(string testDll, TestSelection? selection)
    {
        // Discovery runs once per worker, and it runs the suite's data sources: xUnit 2 pre-enumerates theory rows,
        // NUnit loads TestCaseSource. A row built in a static field is built here and never again, before any mutant is
        // active, so neither a warm run nor a fresh worker's re-read sees a mutant in the code that built it.
        // Record what discovery reaches under the "*" of a hit outside any test, as the other in-process hosts do:
        // that makes the mutant owe a cold run, which discovers with it active.
        MutantContext.Recording = true;
        IMutatoVsTestDriver driver;
        try
        {
            driver = Discover(testDll, selection);
        }
        finally
        {
            MutantContext.Recording = false;
        }

        WarmHostLoop.ExitIfNoCases(driver.TestCount, $"VSTest host: [{driver.AdapterNames}]", testDll, selection);
        MutantContext.CurrentTestResolver = CurrentUidResolver;
        return new VsTestHost(driver, SetUpDeclarations.Read(testDll));
    }

    private static IMutatoVsTestDriver Discover(string testDll, TestSelection? selection)
    {
        var driver = IsolatedMtpHost.CreateVsTestDriver(testDll);
        driver.Discover(
            TestHostRegistry.AdapterFiles(Path.GetDirectoryName(Path.GetFullPath(testDll))!),
            selection.ToFilter(),
            TestSelection.ClassOfQualifiedName,
            TestSelection.MethodOfQualifiedName);
        return driver;
    }

    /// <summary>The cold one-shot on the same adapters: see <see cref="ColdOneShot"/>. It has to run in the agent: a
    /// VSTest test app's generated Main is EMPTY, so `dotnet exec tests.dll` alone runs nothing and exits 0, which
    /// would score every cold mutant Survived.</summary>
    public static async Task<int> RunCold(string testDll, TestSelection? selection, TimeProvider time)
    {
        ColdOneShot.Prepare();
        var driver = Discover(testDll, selection);
        if (driver.TestCount == 0)
        {
            return ColdVerdict.DiscoveryEmpty;
        }

        var host = new VsTestHost(driver);
        return await ColdOneShot.RunAsync(
            driver.DisplayName,
            time,
            (sink, cts) =>
            {
                host.Run(null, sink, quiet: true, cts.Token);
                return Task.FromResult(cts.IsCancellationRequested);
            });
    }

    public int TestCount => driver.TestCount;
    public bool CanRecheck => true;
    public bool FailFastMayDropFailure => false; // the driver records the failure before Cancel()

    // MSTest runs class and assembly set-up inside the first test that needs it.
    public SetUpDeclarations? SetUpInFirstTest
    {
        get;
    }

    public Task RunAllAsync(RunSink sink, CancellationToken ct)
    {
        driver.Run(null, new Bracket(sink), quiet: false, CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
        RunSink sink, CancellationToken ct)
    {
        // Quiet: mutant runs fail tests by design, so no adapter log passthrough.
        Run(uids, sink, quiet: true, ct);
        return Task.FromResult(default(HostRunOutcome));
    }

    private void Run(IReadOnlyList<string>? uids, RunSink sink, bool quiet, CancellationToken ct)
    {
        // The driver wires the token to the adapter's own Cancel(); the poisoned deadline hurries along a test already
        // running, which Cancel() can't stop.
        using (ct.Register(() => MutantContext.ArmDeadline(1)))
        {
            driver.Run(uids, new Bracket(sink), quiet, ct);
        }
    }

    /// <summary>The sink the driver reports to: it sets the current-test cell around each case.</summary>
    internal sealed class Bracket(IMutatoRunSink sink) : IMutatoRunSink
    {
        public void CaseStarting(string uid, string displayName) => CaseStarting(uid, displayName, null);

        public void CaseStarting(string uid, string displayName, string? className)
        {
            SetCurrentUid(uid);
            sink.CaseStarting(uid, displayName, className);
        }

        public void CaseFinished(string uid)
        {
            SetCurrentUid(null);
            sink.CaseFinished(uid);
        }

        public void Result(string uid, bool passed, double millis, string? failDetail) =>
            sink.Result(uid, passed, millis, failDetail);

        public void NonVerdict(string? uid, double millis) => sink.NonVerdict(uid, millis);
    }
}
