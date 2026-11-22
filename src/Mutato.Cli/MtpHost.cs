using System.Globalization;
using Mutato;
using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>
/// The framework-agnostic warm host: hosts the target test assembly through
/// Microsoft.Testing.Platform (MTP) instead of one framework's internals. Each
/// COVER/RUN builds and runs a fresh MTP application (re-discovery per run,
/// ~tens of ms — E16/E28-measured); results come from an IDataConsumer reading
/// TestNodeUpdateMessage; RUN scopes to the covering tests via the platform-level
/// --filter-uid option. A test selection reaches the full passes as the framework's own class
/// filter naming the exact classes it resolved to (see <see cref="TestSelection"/>); the covering
/// tests a RUN names come from those passes, so they are already inside it. Everything MTP-typed lives in Mutato.MtpDriver behind the
/// corlib-only Mutato.HostContract boundary; this adapter is corlib + MutantContext.
/// With isolated=true (the promoted default for --host mtp) the driver is
/// constructed in a test-rooted AssemblyLoadContext where the SUITE's MTP wins the
/// bind — see <see cref="IsolatedMtpHost"/>; isolated=false is the legacy
/// default-context variant (--host mtp-inproc: mutato's MTP wins).
/// </summary>
internal sealed class MtpHost : ITestHost
{
    private readonly IMutatoDriver driver;
    /// <summary>The selection's class filter for a full pass; empty for the whole suite.</summary>
    private readonly string[] filterArgs;

    private MtpHost(IMutatoDriver driver, string[] filterArgs)
    {
        this.driver = driver;
        this.filterArgs = filterArgs;
    }

    public static MtpHost Create(string testDll, TestSelection? selection, bool isolated)
    {
        // Spelled before the driver loads anything, so a selection MTP can't be told about fails without a run.
        var filterArgs = selection is null
            ? []
            : TestHostRegistry.MtpFilterArgs(Path.GetDirectoryName(Path.GetFullPath(testDll))!, selection,
                TestSelection.CandidateClasses(testDll));
        var driver = isolated
            ? IsolatedMtpHost.CreateDriver(testDll)
            : new global::Mutato.MtpDriver.MtpTestDriver(testDll);
        driver.Prime();
        MutantContext.CurrentTestResolver = driver.BuildCurrentTestResolver();
        return new MtpHost(driver, filterArgs);
    }

    public int TestCount => 0; // MTP can't count cases without a run
    public bool CanRecheck => true;
    // A fail-fast abort can tear the MTP session down before the failing result reaches the
    // consumer (observed with TUnit --fail-fast) — the loop re-runs ambiguous bails plain.
    public bool FailFastMayDropFailure => true;

    public async Task RunAllAsync(RunSink sink, CancellationToken ct) =>
        await driver.RunAsync(filterArgs, failFast: false, sink);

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
        runArgs.Add((timeoutMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "s");
        int rc = 0;
        try
        {
            rc = await driver.RunAsync(runArgs.ToArray(), failFast, sink);
        }
        catch (Exception) { }
        // rc 3 = ExitCodes.TestSessionAborted (--timeout / Ctrl+C): the platform's verdict on
        // cancellation outranks the loop's token. rc 2 = AtLeastOneTestFailed: trust it even
        // if the failing result message was dropped by a fail-fast teardown.
        return new HostRunOutcome(CancelledOverride: rc == 3, FrameworkSawFailure: rc == 2);
    }
}
