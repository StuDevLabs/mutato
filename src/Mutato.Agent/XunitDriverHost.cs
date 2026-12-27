using System.Collections.Concurrent;
using Mutato;
using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>
/// The in-process host for xUnit v3: discover once, then run each mutant's cases without building an application or
/// discovering again. Everything xUnit-typed sits in a driver built per major (Mutato.Xunit3Driver against 3.x,
/// Mutato.XunitDriver against 4.x; see <see cref="TestHostRegistry.XunitDriverFor"/>), because a driver built for one
/// major can't read a suite on another. The driver binds the suite's own xUnit (see
/// <see cref="IsolatedMtpHost"/>).
/// </summary>
internal sealed class XunitDriverHost : ITestHost
{
    private readonly IMutatoXunitDriver driver;

    private XunitDriverHost(IMutatoXunitDriver driver) => this.driver = driver;

    public static async Task<XunitDriverHost> CreateAsync(string testDll, TestSelection? selection)
    {
        // The pipeline startup and discovery run only here, once per worker, while on MTP they are part
        // of every pass. Record them so that what only they reach counts as covered, under the "*" a
        // hit outside any test gets. The next pass won't see it again, which sends it to a cold run.
        MutantContext.Recording = true;
        IMutatoXunitDriver driver;
        try
        {
            driver = await CreateDriverAsync(testDll, selection);
        }
        finally
        {
            MutantContext.Recording = false;
        }

        MutantContext.CurrentTestResolver = driver.BuildCurrentTestResolver();
        MutantContext.AsyncFlow = true;
        driver.PublishSingleTest(MutantContext.SetSingleTest);
        return new XunitDriverHost(driver);
    }

    private static async Task<IMutatoXunitDriver> CreateDriverAsync(string testDll, TestSelection? selection)
    {
        try
        {
            var deployed = TestHostRegistry.DeployedXunitV3Core(Path.GetDirectoryName(Path.GetFullPath(testDll))!);
            var driver = TestHostRegistry.XunitDriverFor(deployed) == "Mutato.XunitDriver"
                ? IsolatedMtpHost.CreateXunitDriver(testDll)
                : IsolatedMtpHost.CreateXunit3Driver(testDll);
            await driver.DiscoverAsync(selection.ToFilter());
            return driver;
        }
        catch (Exception ex) when (ex is TypeLoadException or MissingMemberException or FileLoadException or FileNotFoundException)
        {
            // A later minor could move an API the driver binds. Name the way out: without this the run dies on a bare
            // TypeLoadException.
            throw new InvalidOperationException(
                "the in-process xUnit v3 host could not bind this suite's xUnit; --host mtp runs it through "
                + $"the MTP host instead ({ex.GetType().Name}: {ex.Message})", ex);
        }
    }

    public int TestCount => driver.TestCount;
    public bool CanRecheck => true;
    public bool FailFastMayDropFailure => false; // the bail is sink-driven; the failure is recorded first

    public IReadOnlyList<string>? TestsSharingFixture(string scope) => driver.TestsSharingFixture(scope);

    public Task RunAllAsync(RunSink sink, CancellationToken ct) => driver.RunAllAsync(sink);

    public Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
        RunSink sink, CancellationToken ct) =>
        RunTestsAsync(uids, timeoutMs, failFast, sink, ct, caseBudgets: null);

    public async Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
        RunSink sink, CancellationToken ct, IReadOnlyDictionary<string, int>? caseBudgets) =>
        new(CancelledOverride: await driver.RunTestsAsync(uids, sink, ct, failFast, caseBudgets));

    /// <summary>The cold one-shot on the same driver: see <see cref="ColdOneShot"/>.</summary>
    public static async Task<int> RunCold(string testDll, TestSelection? selection, TimeProvider time)
    {
        ColdOneShot.Prepare();
        var driver = await CreateDriverAsync(testDll, selection);
        return driver.TestCount == 0
            ? ColdVerdict.DiscoveryEmpty
            : await ColdOneShot.RunAsync(
                driver.DisplayName,
                time,
                (sink, cts) => driver.RunTestsAsync([], sink, cts.Token));
    }
}

/// <summary>
/// The cold one-shot's logic for the hosts that run it in their own worker (xUnit v3, NUnit and VSTest), with no
/// framework type in it. Replays the whole suite once in a fresh process with the mutant already active
/// (MutantContext's cctor reads MUTANT_ACTIVE_ID) and exits with the verdict in the exit code. It beats a bare exec of
/// the suite: it bails at the first failure, honours MUTANT_STALL_MS, and runs a VSTest app, whose own Main is
/// empty.
/// </summary>
internal static class ColdOneShot
{
    internal static int DeadlineMs =>
        int.TryParse(Environment.GetEnvironmentVariable("MUTANT_DEADLINE_MS"), out var ms) && ms > 0 ? ms : 0;

    /// <summary>Snapshot failures a cold run tolerates before stopping. Collisions are occasional, and
    /// a mutant that fails this many has probably broken them for real.</summary>
    private const int SnapshotFailureLimit = 3;

    /// <summary>The same for tests that found a port taken, as many as a warm run lets by: a suite that starts a server
    /// per test and counts ports up can meet another process's several times over in one run.</summary>
    private const int PortFailureLimit = RunSink.MaxCollided;

    /// <summary>What has to happen before the test assembly loads.</summary>
    public static void Prepare()
    {
        // Deliberately NOT setting MutantContext.HostActive: a cold subprocess advertises itself
        // through MUTANT_ACTIVE_ID (which MutationTesting.IsRunning already reads), so setting it
        // would be a no-op that implied this process is a warm host.

        // A mutated Debug.Assert would FailFast, which reports as a crash rather than the test
        // failure it really is; make it throw (same reason as the warm host).
        System.Diagnostics.Trace.Listeners.Clear();
        System.Diagnostics.Trace.Listeners.Add(new ThrowingTraceListener());
    }

    /// <param name="nameOf">A case's display name, or null when unknown.</param>
    /// <param name="run">Runs every discovered case; returns whether the run was cancelled.</param>
    public static async Task<int> RunAsync(
        Func<string, string?> nameOf,
        TimeProvider time,
        Func<RunSink, CancellationTokenSource, Task<bool>> run)
    {
        // MutantContext's cctor already armed the WOVEN deadline off MUTANT_DEADLINE_MS; mirror the
        // same budget onto the pipeline token so xUnit also stops scheduling further cases.
        var deadlineMs = DeadlineMs;
        using var cts = new CancellationTokenSource(
            deadlineMs > 0 ? TimeSpan.FromMilliseconds(deadlineMs) : Timeout.InfiniteTimeSpan, time);

        // Bail on first failure by EXITING, not by cancelling. A warm lane cancels because it must
        // survive to run the next mutant; a one-shot exists only to decide this one, and the moment a
        // test fails that is decided (the baseline is verified green, so a failure is a kill).
        //
        // Cancel-and-unwind is wrong here, on two counts:
        //   * it cannot end the run. Cancellation stops xUnit SCHEDULING new cases but cannot abort an
        //     in-flight one, and the mutants that matter park a test in an uncancellable wait — so
        //     the run never returns and the bail saves nothing.
        //   * poisoning the woven deadline (ArmDeadline(1)) to hurry in-flight tests along makes every
        //     later checkpoint throw. Fine in a warm lane running only the covering tests; in a
        //     resilience library's full suite it feeds the retry strategies, and a mutant that would
        //     die at once grinds on to the hard kill.
        //
        // The exception is a failure that names a snapshot file or a port in use: it may be another process's doing
        // (Collisions), and stopping there would mean a whole suite again to find out what the rest
        // of it does. So the run goes on and lists those failures for the orchestrator to re-decide,
        // unless enough pile up that the mutant has plainly broken something.
        // The process's own stderr, held from here: a framework may swap Console.Error for its output capture
        // while a test runs (NUnit does), and the bail writes from inside the failing test's callback.
        var stderr = Console.Error;
        long lastResult = Clock.NowMs(time);
        var inflight = new ConcurrentDictionary<string, byte>();
        RunSink sink = null!;
        var collisions = new List<(string Uid, string? Detail, string On)>();

        void WriteCollisions()
        {
            lock (collisions)
            {
                foreach (var (uid, detail, _) in collisions)
                {
                    stderr.WriteLine(ColdVerdict.FormatKilledBy(uid, detail));
                }
            }
        }

        sink = new RunSink
        {
            OnFailure = (uid, detail) =>
            {
                var collision = Collisions.Enabled ? Collisions.NameIn(detail) : null;
                if (collision is not null)
                {
                    lock (collisions)
                    {
                        collisions.Add((uid, detail, collision));
                        var ports = collisions.Count(c => c.On == Collisions.Port);
                        if (ports < PortFailureLimit && collisions.Count - ports < SnapshotFailureLimit)
                        {
                            return;
                        }
                    }
                }

                try
                {
                    stderr.WriteLine("mutato: cold verdict — killed by " + (detail ?? "a failing test"));
                    if (collision is not null)
                    {
                        WriteCollisions();
                    }
                    else
                    {
                        stderr.WriteLine(ColdVerdict.FormatKilledBy(uid, detail));
                    }
                    stderr.WriteLine(ColdVerdict.FormatTestsRun(sink.Passed, sink.Failed));
                    stderr.Flush();
                }
                catch { /* the exit code is the verdict; diagnostics are best-effort */ }
                Environment.Exit(ColdVerdict.TestFailed);
            },
            OnCaseStarting = (uid, _) => inflight[uid] = 0,
            OnCaseFinished = uid => inflight.TryRemove(uid, out _),
            OnResult = _ => Interlocked.Exchange(ref lastResult, Clock.NowMs(time)),
        };

        // Stall guard: silence is the only signal a parked-thread hang gives off. Sized by the
        // orchestrator off the slowest baseline test (0 = off, when it has no timings to size from).
        var stallMs = int.TryParse(Environment.GetEnvironmentVariable("MUTANT_STALL_MS"), out var st) && st > 0
            ? st
            : 0;
        using var wdStop = new CancellationTokenSource();
        var watchdog = stallMs <= 0 ? Task.CompletedTask : Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), time, wdStop.Token).ConfigureAwait(false);
                    if (Clock.NowMs(time) - Interlocked.Read(ref lastResult) <= stallMs)
                    {
                        continue;
                    }
                    // Name what we were waiting on: this line is the whole diagnostic for a hang that
                    // would otherwise report as an anonymous hard kill.
                    var stuck = inflight.Keys.Select(u => nameOf(u) ?? u).Take(3).ToArray();
                    stderr.WriteLine($"{ColdVerdict.StallLinePrefix} — no test completed for {stallMs} ms"
                        + (stuck.Length > 0 ? "; in flight: " + string.Join(", ", stuck) : " (nothing in flight)"));
                    stderr.WriteLine(ColdVerdict.FormatTestsRun(sink.Passed, sink.Failed));
                    stderr.Flush();
                    // Straight out, for the same reason the first-failure bail exits: nothing here is
                    // salvageable, and the wait that got us stuck is by definition one that a
                    // cancellation cannot reach. Verdict-neutral — a stall scores Killed either way.
                    Environment.Exit(ColdVerdict.Stalled);
                    return;
                }
            }
            catch (OperationCanceledException) { }
        });

        bool cancelled;
        try
        {
            cancelled = await run(sink, cts);
        }
        catch (OperationCanceledException)
        {
            cancelled = cts.IsCancellationRequested;
        }
        finally
        {
            MutantContext.DisarmDeadline();
            wdStop.Cancel();
        }

        stderr.WriteLine(ColdVerdict.FormatTestsRun(sink.Passed, sink.Failed));

        // Reached for a failing mutant only when every failure could be another process's doing. Any other
        // failure exits the process in OnFailure.
        if (sink.Failed > 0)
        {
            WriteCollisions();
            if (!cancelled)
            {
                stderr.WriteLine(ColdVerdict.SuiteFinishedLine);
            }
            stderr.Flush();
            return ColdVerdict.TestFailed;
        }

        // Cancelled without a failure = the deadline elapsed mid-suite. NOT a clean green: the
        // suite never finished, so it must not be reported as a survivor.
        return cancelled ? ColdVerdict.Incomplete : ColdVerdict.Survived;
    }
}
