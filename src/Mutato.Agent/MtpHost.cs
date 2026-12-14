using System.Globalization;
using Mutato;
using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>
/// The framework-agnostic warm host: hosts the target test assembly through
/// Microsoft.Testing.Platform (MTP) instead of one framework's internals. Each
/// COVER/RUN builds and runs a fresh MTP application (re-discovery per run,
/// ~tens of ms); results come from an IDataConsumer reading
/// TestNodeUpdateMessage; RUN scopes to the covering tests via the platform-level
/// --filter-uid option. A test selection reaches the full passes as the framework's own class
/// filter naming the exact classes it resolved to (see <see cref="TestSelection"/>); the covering
/// tests a RUN names come from those passes, so they are already inside it. Everything MTP-typed lives in Mutato.MtpDriver behind the
/// corlib-only Mutato.HostContract boundary; this adapter is corlib + MutantContext.
/// The driver binds the SUITE's own MTP: see <see cref="IsolatedMtpHost"/>.
/// </summary>
internal sealed class MtpHost : ITestHost
{
    private const int TestsFailed = 2;
    private const int TestSessionAborted = 3;
    private const int ZeroTests = 8;

    private readonly IMutatoDriver driver;
    private readonly bool mstest;
    private readonly string[] settingsArgs;
    /// <summary>The selection's class filter for a full pass; empty for the whole suite.</summary>
    private readonly string[] filterArgs;

    private MtpHost(IMutatoDriver driver, string[] filterArgs, bool mstest, string[] settingsArgs)
    {
        this.driver = driver;
        this.filterArgs = filterArgs;
        this.mstest = mstest;
        this.settingsArgs = settingsArgs;
    }

    public static MtpHost Create(string testDll, TestSelection? selection, string[]? mstestArgs = null)
    {
        var mstest = mstestArgs is not null;
        if (mstestArgs is { Length: 0 })
        {
            throw new InvalidOperationException("The MSTest worker needs prepared runner settings.");
        }
        // Spelled before the driver loads anything, so a selection MTP can't be told about fails without a run.
        var filterArgs = selection is null
            ? []
            : TestHostRegistry.MtpFilterArgs(Path.GetDirectoryName(Path.GetFullPath(testDll))!, selection,
                TestSelection.CandidateClasses(testDll));
        var driver = IsolatedMtpHost.CreateDriver(testDll, mstest);
        driver.Prime();
        MutantContext.CurrentTestResolver = mstest ? VsTestHost.CurrentUidResolver : driver.BuildCurrentTestResolver();
        return new MtpHost(driver, filterArgs, mstest, mstestArgs ?? []);
    }

    public static async Task<int> RunColdMSTest(string testDll, string[] mstestArgs, TimeProvider time)
    {
        ColdOneShot.Prepare();
        var host = Create(testDll, selection: null, mstestArgs);
        var noTests = false;
        var deadlineMs = ColdOneShot.DeadlineMs;
        var verdict = await ColdOneShot.RunAsync(_ => null, time, async (sink, cts) =>
        {
            var rc = await host.RunMSTestAsync(deadlineMs > 0 ? ["--timeout", TimeoutArgument(deadlineMs)] : [], sink);
            noTests = rc == ZeroTests;
            return rc == TestSessionAborted || cts.IsCancellationRequested;
        });
        return noTests ? ColdVerdict.DiscoveryEmpty : verdict;
    }

    public int TestCount => 0; // MTP can't count cases without a run
    public bool CanRecheck => true;
    // A fail-fast abort can tear the MTP session down before the failing result reaches the
    // consumer (as TUnit --fail-fast can) — the loop re-runs ambiguous bails plain.
    public bool FailFastMayDropFailure => !mstest;

    public async Task RunAllAsync(RunSink sink, CancellationToken ct)
    {
        if (mstest)
        {
            var rc = await RunMSTestAsync(filterArgs, sink);
            if (rc == TestSessionAborted)
            {
                throw new InvalidOperationException("The MSTest MTP baseline was aborted.");
            }
        }
        else
        {
            await driver.RunAsync(filterArgs, failFast: false, sink);
        }
    }

    public async Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
        RunSink sink, CancellationToken ct)
    {
        // Named tests by uid (the coverage pass found them, so they are inside any selection); none means the
        // whole of it.
        var runArgs = new List<string>(uids.Count > 0 ? ["--filter-uid", .. uids] : filterArgs);

        // Cooperative cancellation: MTP's RunAsync takes no token, but the platform's
        // built-in --timeout option arms its OWN cancellation source (the same token
        // Ctrl+C trips, flowing into the framework adapters) — and since we build a
        // fresh app per RUN, it can carry this mutant's adaptive budget. A run that
        // blows the budget is cancelled in-process and RunAsync returns exit code 3
        // (test session aborted) with the worker still warm — no hard-kill, no respawn.
        // Truly-stuck native waits still ignore it and ride the orchestrator's outer
        // timeout, exactly like the other hosts. (The loop's token has nothing to grab
        // here — the woven-deadline poison it also applies is the cooperative lever.)
        runArgs.Add("--timeout");
        runArgs.Add(TimeoutArgument(timeoutMs));
        if (mstest)
        {
            // The loop cancels the token to bail on a failure or end an overstay: MSTest then starts no further test.
            int exitCode;
            using (ct.Register(driver.RequestStop))
            {
                exitCode = await RunMSTestAsync(runArgs.ToArray(), sink);
            }

            return new HostRunOutcome(
                CancelledOverride: exitCode == TestSessionAborted ? true : null,
                FrameworkSawFailure: exitCode == TestsFailed);
        }
        int rc = 0;
        try
        {
            rc = await driver.RunAsync(runArgs.ToArray(), failFast, sink);
        }
        catch (Exception) { }
        // rc 3 = ExitCodes.TestSessionAborted (--timeout / Ctrl+C): the platform's verdict on
        // cancellation outranks the loop's token. rc 2 = AtLeastOneTestFailed: trust it even
        // if the failing result message was dropped by a fail-fast teardown.
        return new HostRunOutcome(CancelledOverride: rc == TestSessionAborted, FrameworkSawFailure: rc == TestsFailed);
    }

    private static string TimeoutArgument(int milliseconds) =>
        (milliseconds / 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "s";

    private async Task<int> RunMSTestAsync(string[] args, RunSink sink)
    {
        VsTestHost.SetCurrentUid(null);
        try
        {
            var rc = await driver.RunAsync([.. settingsArgs, .. args], failFast: false, new VsTestHost.Bracket(sink));
            if (rc is not (0 or TestsFailed or TestSessionAborted or ZeroTests)
                || (rc == TestsFailed && sink.Failed == 0))
            {
                throw new InvalidOperationException(
                    $"The MSTest MTP runner exited with code {rc} without a usable result.");
            }

            return rc;
        }
        finally
        {
            VsTestHost.SetCurrentUid(null);
        }
    }
}
