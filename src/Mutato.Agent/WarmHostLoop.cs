using Mutato;
using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>
/// What a test framework must answer for the warm worker; everything else — the stdio
/// protocol, coverage/sidecar writes, budget arming, the overstay watchdog, heartbeats,
/// first-failure bail and the RES verdict — lives once in <see cref="WarmHostLoop"/>.
/// Implementations: <see cref="XunitDriverHost"/>, <see cref="MtpHost"/>, <see cref="TUnitRunnerHost"/>,
/// <see cref="NUnitHost"/>, <see cref="VsTestHost"/>.
/// </summary>
internal interface ITestHost
{
    /// <summary>Up-front case count for READY; 0 when the host cannot count without a run (MTP).</summary>
    int TestCount
    {
        get;
    }

    /// <summary>Whether the host can honestly run the whole suite a second time
    /// (RECHECK). False answers `RECHECKED -1 0 0` — "unsupported", never silence.</summary>
    bool CanRecheck
    {
        get;
    }

    /// <summary>True when the framework's own fail-fast can tear the session down before the
    /// failing result reaches the sink (observed with TUnit --fail-fast): the loop then re-runs
    /// a zero-failure, early-ended run once WITHOUT fail-fast for the definitive verdict.</summary>
    bool FailFastMayDropFailure
    {
        get;
    }

    /// <summary>Called before a mutant is armed, so nothing done here runs under it or spends its
    /// budget.</summary>
    void PrepareRun()
    {
    }

    /// <summary>Discard the host's current test-execution thread and run subsequent tests on a fresh thread, so a
    /// failing mutant that left <c>[ThreadStatic]</c> state corrupted does not poison the worker. Returns true when
    /// the host swapped threads, allowing a failed inline clean-replay to retry once on the fresh thread.</summary>
    bool ResetExecutionThread() => false;

    /// <summary>The tests that share the fixture a <see cref="FixtureScope"/> id names, for a host whose resolver
    /// answers one while a fixture is built; null for an id it didn't hand out.</summary>
    IReadOnlyList<string>? TestsSharingFixture(string scope) => null;

    /// <summary>The class and assembly set-up the suite declares, for a host whose framework runs it inside the first
    /// test that needs it, after that test is reported started; null when it declares none, or its framework runs set-up
    /// outside any test.</summary>
    SetUpDeclarations? SetUpInFirstTest => null;

    /// <summary>One full suite pass (COVER / RECHECK without a list). Never fail-fast — the baseline must
    /// run everything.</summary>
    Task RunAllAsync(RunSink sink, CancellationToken ct);

    /// <summary>Run one mutant's covering tests (uids the host cannot match are skipped;
    /// an empty list keeps the host's historical whole-suite/no-op meaning). The token is the
    /// loop's cooperative kill switch — total budget, first-failure bail, overstay watchdog —
    /// and each host wires it to whatever cancel mechanism its framework has. Exceptions other
    /// than <see cref="OperationCanceledException"/> should propagate if the host wants a crash
    /// to kill the worker (the orchestrator respawns and scores the mutant Killed).
    /// <paramref name="timeoutMs"/> is the same total budget the token already carries. Only
    /// <see cref="MtpHost"/> reads it: MTP's run takes no token, so the budget has to reach it as the
    /// platform's own --timeout option on the fresh application each run builds.</summary>
    Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
        RunSink sink, CancellationToken ct);

    /// <summary><see cref="RunTestsAsync(IReadOnlyList{string}, int, bool, RunSink, CancellationToken)"/> with the
    /// orchestrator's per-test budgets, for hosts that size execution stages from them.</summary>
    Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
        RunSink sink, CancellationToken ct, IReadOnlyDictionary<string, int>? caseBudgets) =>
        RunTestsAsync(uids, timeoutMs, failFast, sink, ct);
}

/// <summary>Framework-level outcome of one <see cref="ITestHost.RunTestsAsync"/> call — the
/// two facts the loop cannot observe through the sink. <see cref="CancelledOverride"/> is
/// non-null when the framework knows better than the loop's token whether the run was
/// cancelled (MTP's exit code 3; xUnit's own pipeline source, which the framework itself can
/// trip). <see cref="FrameworkSawFailure"/> means the framework reported at least one failing
/// test even if the failing result message was dropped (MTP exit code 2).</summary>
internal readonly record struct HostRunOutcome(bool? CancelledOverride = null, bool FrameworkSawFailure = false);

/// <summary>
/// The warm worker's protocol loop, once for every host: READY, then over stdin
/// COVER (record per-mutant coverage + baseline verdict), RECHECK (the second unmutated
/// pass), RUN (one mutant's covering tests with ActiveId flipped in-process),
/// and BYE. Owns everything framework-agnostic: budget arming (woven deadline +
/// envelope guard), the per-test overstay watchdog, PRG heartbeats, first-failure bail, the
/// coverage/sidecar files and the RES verdict.
/// </summary>
internal static class WarmHostLoop
{
    /// <summary>What a RUN's budget is armed to while no test runs: far enough never to fire, so it stands
    /// paused until the next start arms what is left.</summary>
    private const int PausedMs = int.MaxValue;

    /// <summary>Grace after <c>Poison()</c> on an overstaying test for a cooperative cancel or woven checkpoint
    /// to unwind before the worker exits with <see cref="WorkerExit.Overstay"/>. Verdict-neutral: both cooperative
    /// unwind and overstay exit score Killed.</summary>
    internal const int OverstayGraceMs = 150;

    /// <summary>Grace after a clean first-failure bail for in-flight sibling tests to unwind after
    /// <c>Poison()</c>. Past this, an uncancellable sibling is stuck and the worker emits the observed clean kill
    /// before exiting rather than stalling until an outer silence hard kill.</summary>
    private const int BailUnwindGraceMs = 1000;

    /// <summary>How often the tests that found their port taken are run again before that counts as a failure, and the
    /// wait before each, times its number: long enough for a neighbour's test to finish with the port.</summary>
    internal const int CollisionRetries = 3;
    private const int CollisionRetryDelayMs = 100;

    /// <summary>The least of a run's budget worth running them again in. With less, what could follow is a timeout, a
    /// verdict on the mutant, where a collision left as it is gets decided after the sweep.</summary>
    private const int CollisionRetryFloorMs = 1000;

    /// <summary>The warm preamble, run BEFORE the host adapter is built: flip on the
    /// user-visible host flag, claim the real stdout for the IPC channel and re-route
    /// Console.Out to stderr (test chatter must not corrupt the protocol), and make a mutated
    /// Debug.Assert throw instead of FailFast-ing the worker.</summary>
    public static TextWriter Preamble()
    {
        MutantContext.HostActive = true; // user hooks (MutationTesting.IsRunning) light up
        CarriedExceptions.Install(); // tag every thrown exception with the run that threw it first
        // Synchronized, because the protocol has more than one writer and a StreamWriter is not
        // thread-safe: PRG heartbeats come off framework threads, RES/COVERED off the loop's, and
        // a BIND notice can come off whatever thread the resolver happened to fire on.
        // Two of those interleaving mid-line would corrupt a reply the orchestrator reads as
        // "no answer" — i.e. a hard-kill and a fabricated verdict. One wrapper makes every
        // WriteLine atomic; the explicit `lock (ipc)` in WorkerProtocol.Heartbeat stays because it
        // guards the throttle's read-modify-write, not just the write.
        var ipc = TextWriter.Synchronized(new StreamWriter(Console.OpenStandardOutput(), WorkerProtocol.Utf8)
        {
            AutoFlush = true
        });
        Console.SetOut(new StreamWriter(Console.OpenStandardError(), WorkerProtocol.Utf8) { AutoFlush = true });
        // The odometer installed in AgentEntry pushes a BIND notice when one assembly name keeps
        // coming back unresolved. It is installed before this point, so this is where it
        // gets somewhere to write.
        BindMissOdometer.AttachIpc(ipc);
        System.Diagnostics.Trace.Listeners.Clear();
        System.Diagnostics.Trace.Listeners.Add(new ThrowingTraceListener());
        return ipc;
    }

    /// <summary>Serve the protocol until BYE / EOF.</summary>
    /// <param name="hostName">The host this worker really built, reported to the parent.</param>
    /// <param name="fallbackReason">Why that isn't the host the parent asked for, if it isn't.</param>
    /// <param name="time">The clock of every budget, watchdog and heartbeat the loop keeps. The woven deadline inside
    /// the mutated code keeps its own.</param>
    public static async Task ServeAsync(ITestHost host, TextReader commands, TextWriter ipc, TimeProvider time,
        string? hostName = null, string? fallbackReason = null, Action<int>? exit = null)
    {
        ipc.WriteLine(WorkerProtocol.FormatReady(host.TestCount, hostName, fallbackReason));

        // Test uid -> its passing results in the coverage pass: what a second pass over some of the tests must match.
        IReadOnlyDictionary<string, int> passes = new Dictionary<string, int>();
        string? line;
        while ((line = commands.ReadLine()) is not null)
        {
            if (line == "BYE")
            {
                break;
            }

            // STATS — a diagnostic probe, never sent by the orchestrator. The
            // rerun-drift harness interleaves it with reruns to watch what GROWS inside a
            // reused worker: loaded assemblies and AssemblyLoadContext.All are the leading
            // candidates for "the same tests cost more every time". Read-only and allocation-
            // light — no GC is forced, so the heap figure is what the run left behind.
            if (line == "STATS")
            {
                ipc.WriteLine(Stats());
                continue;
            }

            if (line.StartsWith("COVER ", StringComparison.Ordinal))
            {
                passes = await CoverAsync(host, ipc, time, line.Substring(6));
                continue;
            }

            // RECHECK <covfile> — the SECOND unmutated pass. Identical to COVER except its
            // coverage lands in a separate file, so the orchestrator can diff the two passes: a
            // mutant covered in pass 1 but absent in pass 2 sits in code that only runs on FIRST
            // TOUCH (a static memo, a Lazy<T>, one-time registration), and no warm worker that has
            // already run another mutant can honestly evaluate it — it belongs in a cold one-shot.
            // The pass/fail counts double as an in-process idempotence check on the suite itself:
            // a suite that cannot survive being run twice in one process makes every warm verdict
            // suspect, and also makes this diff meaningless (a test that failed early in pass 2
            // never reached the code whose absence we would otherwise read as "first touch only").
            // RECHECKPART <covfile> runs only the tests <covfile>.part lists, for a run whose mutants only they reach.
            if (line.StartsWith("RECHECK ", StringComparison.Ordinal))
            {
                if (!host.CanRecheck)
                {
                    ipc.WriteLine(WorkerProtocol.FormatRechecked(-1, 0, 0));
                }
                else
                {
                    await RecheckAsync(host, ipc, time, line.Substring(8), part: null, passes);
                }
                continue;
            }

            if (line.StartsWith("RECHECKPART ", StringComparison.Ordinal))
            {
                var covFile = line.Substring(12);
                if (!host.CanRecheck)
                {
                    ipc.WriteLine(WorkerProtocol.FormatRechecked(-1, 0, 0));
                }
                else
                {
                    await RecheckAsync(host, ipc, time, covFile, WorkerProtocol.ReadPart(covFile), passes);
                }
                continue;
            }

            if (RunCommand.Parse(line) is { } run)
            {
                await RunMutantAsync(host, ipc, time, run, exit ?? Environment.Exit);
            }
        }
    }

    /// <summary>One line of process shape for the STATS probe. Every field is a counter a
    /// per-`RUN` leak would move; threads/working-set come last because they are the ones a
    /// platform can refuse to report (guarded, never fatal — a missing field is a missing
    /// column in the harness, not a dead worker).</summary>
    private static string Stats()
    {
        var s = $"STATS asm={AppDomain.CurrentDomain.GetAssemblies().Length}"
              + $" alc={System.Runtime.Loader.AssemblyLoadContext.All.Count()}"
              + $" heap={GC.GetTotalMemory(forceFullCollection: false)}"
              + $" gc0={GC.CollectionCount(0)} gc2={GC.CollectionCount(2)}"
              // The failed-bind leak reads here directly rather than through its symptoms: a recurring
              // failed bind pins an exception per attempt, so this column grows per
              // rerun exactly when the pathology is live, and is pinned when it is not.
              + $" binds={BindMissOdometer.UnresolvedBinds}"
              // ... and beside the total, the number that actually discriminates: the worst
              // RECURRENCE on a single name. The total's healthy floor is a property of the
              // target (discovery misses before the host ALC has the closure); a name that keeps
              // missing is the pathology, and it is what both the CI guard and the field signal
              // read.
              + $" missrepeat={BindMissOdometer.WorstRepeatedMiss}";
        try
        {
            using var p = System.Diagnostics.Process.GetCurrentProcess();
            s += $" threads={p.Threads.Count} ws={p.WorkingSet64}";
        }
        catch { }
        return s;
    }

    /// <summary>The second unmutated pass: the whole suite, or only the tests in <paramref name="part"/>, whose reply
    /// then carries how many results those passed in the coverage pass.</summary>
    private static async Task RecheckAsync(ITestHost host, TextWriter ipc, TimeProvider time, string covFile,
        IReadOnlyList<string>? part, IReadOnlyDictionary<string, int> passes)
    {
        var (sink, _) = await RunPassAsync(host, ipc, time, recheck: true, part);
        WorkerProtocol.WriteRecheck(covFile, sink.Failures, sink.FailedUids, sink.Classes);
        ipc.WriteLine(WorkerProtocol.FormatRechecked(MutantContext.Coverage.Count, sink.Passed, sink.Failed,
            part?.Sum(uid => passes.GetValueOrDefault(uid))));
    }

    /// <summary>One unmutated pass that records coverage, over the whole suite or only <paramref name="part"/>: its
    /// results, and each case's display name.</summary>
    private static async Task<(RunSink Sink, IReadOnlyDictionary<string, string> Names)> RunPassAsync(ITestHost host,
        TextWriter ipc, TimeProvider time, bool recheck, IReadOnlyList<string>? part = null)
    {
        MutantContext.ActiveId = 0;
        // The first pass keeps what a host recorded while it started (XunitDriverHost).
        if (recheck)
        {
            MutantContext.ClearCoverage();
        }

        // The second pass only has to say which mutants ran (FirstTouchScan reads nothing else). Every
        // test it is given still runs twice, which is what the idempotence half of the check depends on.
        MutantContext.SeenOnly = recheck;
        MutantContext.Recording = true;
        // Throttled "PRG <completed>" heartbeats: completed-CASE count, so the orchestrator
        // can show baseline progress against READY's case total (per-result counting would
        // count theory ROWS and overshoot it).
        long prgLast = 0;
        int prgDone = 0;
        var running = new RunningReporter(ipc, time);
        // Display names for the run history, which names tests the way a person and another checkout
        // would: uids can carry the checkout path.
        var names = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var sink = new RunSink
        {
            Classes = new(StringComparer.Ordinal),
            SetUp = SetUpCarriersOf(host, time),
            Verdicts = recheck ? null : new(StringComparer.Ordinal),
            PassesByTest = recheck ? null : new(StringComparer.Ordinal),
            OnCaseStarting = (uid, displayName) =>
            {
                names.TryAdd(uid, displayName);
                running.Started(uid, displayName);
            },
            OnCaseFinished = uid =>
            {
                running.Finished(uid);
                WorkerProtocol.Heartbeat(ipc, time, ref prgLast, ref prgDone);
            }
        };
        if (part is not null)
        {
            host.PrepareRun();
        }
        using (running)
        {
            await (part is null
                ? host.RunAllAsync(sink, CancellationToken.None)
                : host.RunTestsAsync(part, int.MaxValue, failFast: false, sink, CancellationToken.None));
        }
        MutantContext.Recording = false;
        MutantContext.SeenOnly = false;
        return (sink, names);
    }

    private static async Task<IReadOnlyDictionary<string, int>> CoverAsync(ITestHost host, TextWriter ipc,
        TimeProvider time, string covFile)
    {
        var (sink, names) = await RunPassAsync(host, ipc, time, recheck: false);

        using (var w = new StreamWriter(covFile, false, WorkerProtocol.Utf8))
        {
            foreach (var (mid, uids) in MutantContext.Coverage)
            {
                w.WriteLine($"{mid}\t{string.Join("\t", FixtureCredit.Tests(host, sink.SetUp, uids))}");
            }
        }
        // Per-case baseline durations -> adaptive per-mutant timeout. Invariant, not the
        // ambient culture: this half runs inside the target's test process, which is free
        // to set DefaultThreadCurrentCulture, while CoverageMap reads it back in the CLI's.
        using (var w = new StreamWriter(covFile + ".time", false, WorkerProtocol.Utf8))
        {
            foreach (var (uid, ms) in sink.CaseMillis)
            {
                w.WriteLine(FormattableString.Invariant($"{uid}\t{ms:F1}"));
            }
        }
        using (var w = new StreamWriter(covFile + ".names", false, WorkerProtocol.Utf8))
        {
            foreach (var (uid, name) in names)
            {
                w.WriteLine($"{uid}\t{WorkerProtocol.EscapeName(name)}");
            }
        }
        // Each case's class, where its host said: a slow test's display name can be a bare method name
        // (NUnit's), and the run suggests the class to exclude. Best-effort: it only shapes a hint, which falls back
        // to reading the class off a qualified name, so failing to write it must not cost the coverage pass.
        if (sink.Classes is { IsEmpty: false })
        {
            try
            {
                using var w = new StreamWriter(covFile + ".classes", false, WorkerProtocol.Utf8);
                foreach (var (uid, cls) in sink.Classes)
                {
                    w.WriteLine($"{uid}\t{cls}");
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A partial file is still read row by row; a test missing from it falls back like any other.
            }
        }
        // How long each carrier of class or assembly set-up took, so a later run's carrier isn't read as overstaying.
        if (sink.SetUp?.AllowanceLines() is { Count: > 0 } setUpLines)
        {
            File.WriteAllLines(covFile + ".setup", setUpLines, WorkerProtocol.Utf8);
        }

        // Per-test max magnitude reported through the cooperative envelope guard (only
        // non-empty when the target's tests installed an adapter, e.g. the
        // GuardedTimeProvider) -> per-mutant budget ceiling.
        var budgets = FixtureCredit.Envelopes(host, sink.SetUp, MutantContext.EnvelopeBaseline());
        if (budgets.Count > 0)
        {
            using var w = new StreamWriter(covFile + ".budget", false, WorkerProtocol.Utf8);
            foreach (var (uid, v) in budgets)
            {
                w.WriteLine(FormattableString.Invariant($"{uid}\t{v:F1}"));
            }
        }

        // The tests that ran but never passed or failed: they skip themselves at run time. A mutant run's
        // skips stand in for these, and only these, when the orchestrator checks that its covering tests ran.
        File.WriteAllLines(covFile + ".skip", sink.Verdicts!.Where(kv => !kv.Value).Select(kv => kv.Key),
            WorkerProtocol.Utf8);

        if (sink.Failures.Count > 0) // diagnostics: why baseline isn't green
        {
            File.WriteAllLines(covFile + ".fail", sink.Failures, WorkerProtocol.Utf8);
        }
        // Every failed test, not just the first few with details: what most of them share is a hint of its own.
        WorkerProtocol.WriteFailed(covFile, sink.FailedUids, sink.Classes);

        // Before COVERED, so they reach the reader that is still waiting for it: the whole suite has
        // run by now, so every library a quirk looks for has loaded if the suite uses it at all.
        foreach (var quirk in SuiteQuirks.Results)
        {
            ipc.WriteLine(quirk.Format());
        }

        ipc.WriteLine(WorkerProtocol.FormatCovered(MutantContext.Coverage.Count, sink.Passed, sink.Failed));
        return sink.PassesByTest!;
    }

    // Fault injection for the drift watch's tests, in the same family as the STATS probe
    // above: never set by a real run, and the ONLY way to exercise the detector end to end
    // without a target that genuinely leaks. DRIFT_MS makes each successive RUN in this worker
    // cost n × the given ms — the same tests getting slower every time.
    // HANG makes every RUN wait out its whole budget and answer a cancelled RES, which is what a
    // mutant hanging inside its covering tests looks like from the orchestrator.
    // SQUEEZE=n times out the FIRST run of every nth mutant this worker is given, and lets every
    // later run of the same mutant behave normally — a budget spent under contention,
    // indistinguishable from a hang on one reading and obviously not one on two. It is the fault
    // requeue-once exists for. SCATTERED rather than every-run: the completed runs in between
    // clear the timeout burst, as in the real case, which separates this from the burst rule's
    // territory.
    private static readonly int InjectDriftMs =
        int.TryParse(EnvKnobs.InjectDriftMs.Value, out var ms) ? ms : 0;
    private static readonly bool InjectHang = EnvKnobs.InjectHang.Value == "1";
    private static readonly int InjectSqueezeEvery =
        int.TryParse(EnvKnobs.InjectSqueeze.Value, out var n) && n > 0 ? n : 0;
    private static int injectRunOrdinal, injectSqueezeOrdinal;
    private static readonly HashSet<int> injectSqueezed = new();

    private static async Task RunMutantAsync(ITestHost host, TextWriter ipc, TimeProvider time, RunCommand cmd,
        Action<int> exitProcess)
    {
        if (InjectHang)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(cmd.TimeoutMs), time);
            // Passed == requested keeps this off the passed-count gate's path: the fault under
            // test is a timeout, not an under-run.
            ipc.WriteLine(WorkerProtocol.FormatRes(cmd.MutantId, cmd.Tests.Count, 0, cancelled: true));
            return;
        }

        // The ordinal advances on every run, so a REQUEUED mutant landing back on a squeeze
        // ordinal is caught by the already-squeezed set and runs honestly — which is the
        // requeue-ONCE property this exists to exercise, not an escape hatch.
        if (InjectSqueezeEvery > 0 && ++injectSqueezeOrdinal % InjectSqueezeEvery == 1 % InjectSqueezeEvery
            && injectSqueezed.Add(cmd.MutantId))
        {
            // Answered immediately rather than after the budget: what is under test is the
            // orchestrator's response to a cancelled RES, not how long it waited for one, and a
            // real squeeze's wall would make the E2E's runtime a function of the fixture's
            // budgets. Passed == requested, as above, keeps it off the under-run path.
            ipc.WriteLine(WorkerProtocol.FormatRes(cmd.MutantId, cmd.Tests.Count, 0, cancelled: true));
            return;
        }

        if (InjectDriftMs > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(InjectDriftMs * ++injectRunOrdinal), time);
        }

        var commandStarted = time.GetTimestamp();
        var uids = cmd.Tests.Select(t => t.Uid).ToArray();
        var requestedUids = new HashSet<string>(uids, StringComparer.Ordinal);
        var caseBudget = new Dictionary<string, int>();
        foreach (var (uid, budget) in cmd.Tests)
        {
            if (budget > RunCommand.NoBudget)
            {
                caseBudget[uid] = budget;
            }
        }

        MutantContext.ActiveId = 0;
        host.PrepareRun();
        MutantContext.ActiveId = cmd.MutantId;
        // Once per command, not per RunOnce: a fail-fast rerun's tests may find answers its first attempt cached, and
        // those were built with this mutant active, so the first attempt's reach still counts. Tracked per test whether
        // or not the recheck is on: with it off, the orchestrator still keeps such a survivor out of the history.
        MutantContext.BeginReach(perTest: true);
        CarriedExceptions.BeginRun(cmd.MutantId);
        // Throttled PRG heartbeats on test completion -> orchestrator hard-kills on
        // INACTIVITY (silence) instead of waiting out the full total budget.
        long prgLast = 0;
        int resWritten = 0;

        bool TryClaimRes() => Interlocked.Exchange(ref resWritten, 1) == 0;

        void WriteResLine(int passed, int failedCount, bool isCancelled, bool isGuardKill, int carried,
            double elapsedRunMs, double elapsedTestMs, string? firstFailedUid, string? firstFailDetail,
            string? msgHash, int skippedCount, int passedTestCount, Reach reachValue, CleanReplayOutcome? replay,
            bool workerExiting) =>
            ipc.WriteLine(WorkerProtocol.FormatRes(cmd.MutantId, passed, failedCount, isCancelled,
                firstFailedUid, firstFailDetail, carried, elapsedRunMs, elapsedTestMs, msgHash,
                guardKill: isGuardKill, skipped: skippedCount, passedTests: passedTestCount,
                reach: reachValue, cleanReplay: replay, workerExiting: workerExiting));

        bool EmitRes(int passed, int failedCount, bool isCancelled, bool isGuardKill, int carried,
            double elapsedRunMs, double elapsedTestMs, string? firstFailedUid, string? firstFailDetail,
            string? msgHash, int skippedCount, int passedTestCount, Reach reachValue, CleanReplayOutcome? replay,
            bool workerExiting)
        {
            if (!TryClaimRes())
            {
                return false;
            }

            WriteResLine(passed, failedCount, isCancelled, isGuardKill, carried, elapsedRunMs, elapsedTestMs,
                firstFailedUid, firstFailDetail, msgHash, skippedCount, passedTestCount, reachValue, replay,
                workerExiting);
            return true;
        }

        async Task<(HostRunOutcome Outcome, RunSink Sink, bool TokenCancelled, bool Bailed, bool GuardFirst)> RunOnce(
            string[] runUids, HashSet<string> runRequested, Dictionary<string, int> runCaseBudget, int runTimeoutMs,
            bool failFast, bool reportTicks, bool reportOverstay, Func<RunSink, bool, bool, bool>? onOverstayExit,
            bool tolerateCollisions = false, RunSink? continues = null)
        {
            // Bail on first failure: ONE failing covering test kills the mutant, so the remaining
            // covering tests are pure waste. Cancelling the token stops the framework (where it
            // honours cancellation) and poisoning the woven deadline makes tests already in
            // flight throw at their next checkpoint. `bailed` keeps the RES cancelled-flag
            // honest — a bail is a normal kill, not a coop-timeout.
            bool bailed = false;
            // The run's first failure came after a woven guard threw: the deadline ended it, not an assertion.
            // Read at the first failure, before the bail's own ArmDeadline(1) fires guards of its own.
            bool guardFirst = false;
            long bailAt = -1;

            // Total budget on the token (cooperative: a hung mutant that honours it unwinds
            // and the worker stays warm; a truly-stuck native wait rides the orchestrator's
            // outer timeout instead) + the same budget on the woven deadline checkpoints, so
            // a mutant that spins without observing the token dies in-process too.
            // Both count only the time a test is running. A run builds its class fixtures
            // again, each before its class's first test, and one can take seconds with no test
            // running (a Testcontainers database), which is the suite's cost, not the mutant's: a
            // warm mutant's own code runs in tests (one hit outside any runs cold). So both clocks
            // run only while a test does: started when one starts with none running, stopped when
            // the last running one finishes (Started/Finished), and while none runs the watchdog
            // below tells the orchestrator so (an idle heartbeat), so neither clock reads set-up
            // or teardown as a hang.
            using var cts = new CancellationTokenSource(Timeout.InfiniteTimeSpan, time);
            var gate = new object();
            // Under gate: begun once the first test starts; poisoned once a bail or an overstay has cut the run
            // short, whose deadline must stand; overstayed if it was the overstay; bailing while a bail's cancel runs
            // its callbacks; stopped once the run is over, so nothing re-arms after the disarm.
            bool begun = false, poisoned = false, overstayed = false, bailing = false, stopped = false;
            // Under gate: the cases started and not yet finished (a count per uid, in case a host overlaps rows), when
            // the latest stretch with one running began, and the test time spent before it.
            var running = new Dictionary<string, int>(StringComparer.Ordinal);
            long busySince = 0, busyMs = 0;

            // Under gate: the run's budget, msLeft from now, on the token and the woven deadline.
            void Arm(int msLeft)
            {
                if (poisoned || stopped)
                {
                    return;
                }

                try
                {
                    cts.CancelAfter(msLeft);
                }
                catch (ObjectDisposedException) { }
                MutantContext.ArmDeadline(msLeft);
            }

            // A case started. From none running, the clock resumes with what is left of the budget (all of it the first
            // time), and the orchestrator hears of it: a test is running now, whatever the last idle beat said.
            void Started(string uid)
            {
                lock (gate)
                {
                    var resumed = running.Count == 0;
                    running[uid] = running.GetValueOrDefault(uid) + 1;
                    if (!resumed)
                    {
                        return;
                    }

                    begun = true;
                    busySince = Clock.NowMs(time);
                    Arm((int)Math.Max(1, runTimeoutMs - busyMs));
                    // Under the gate, as the idle beat is: the last word the orchestrator reads is the latest state.
                    // A host may still report once its run has returned; the orchestrator would read that as the next run's.
                    if (!stopped)
                    {
                        WorkerProtocol.Heartbeat(ipc, time, ref prgLast, cmd.MutantId, 0);
                    }
                }
            }

            // A case finished. To none running, the test time is charged and both clocks stop until the next start, so
            // neither fires in set-up, teardown or the gap between classes. A budget already spent stays spent.
            void Finished(string uid)
            {
                lock (gate)
                {
                    if (!running.TryGetValue(uid, out var n))
                    {
                        return;
                    }

                    if (n > 1)
                    {
                        running[uid] = n - 1;
                        return;
                    }

                    running.Remove(uid);
                    if (running.Count > 0)
                    {
                        return;
                    }

                    busyMs += Clock.NowMs(time) - busySince;
                    if (busyMs < runTimeoutMs)
                    {
                        Arm(PausedMs);
                    }
                }
            }

            // Under gate: the woven deadline goes first, since the cancel's callbacks can end the whole run, disarm it, and
            // go on to the next run's arm. False once the run is over.
            bool Poison()
            {
                if (stopped)
                {
                    return false;
                }

                poisoned = true;
                MutantContext.ArmDeadline(1);
                return true;
            }

            // The cancel runs the host's callbacks inline, so a host that runs its tests one by one has stopped before it
            // starts the next. They can run a test's own clean-up too, which may block: outside the gate, so the watchdog
            // can still end the worker. Once the run is over its host has dropped its callbacks, so this does nothing.
            void BailOnFailure()
            {
                lock (gate)
                {
                    if (!Poison())
                    {
                        return;
                    }

                    bailing = true;
                }

                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException) { }
                finally
                {
                    lock (gate)
                    {
                        bailing = false;
                    }
                }
            }

            // From the watchdog, which must outlive a clean-up that blocks: the callbacks run on another thread.
            void CancelOverstay()
            {
                lock (gate)
                {
                    if (Poison())
                    {
                        overstayed = true;
                        // A callback that throws is the suite's own; read, it isn't raised as unobserved in its process.
                        cts.CancelAsync().ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    }
                }
            }
            // Per-test overstay watchdog: each covering test carries its OWN budget (from its
            // baseline). A hang is the CURRENT test overstaying that budget — detectable in
            // ~1s even when the mutant is also covered by legitimately slow tests.
            var inflight = new System.Collections.Concurrent.ConcurrentDictionary<string, (long Start, int Budget)>();
            var guardsAtStart = MutantContext.GuardFiredCount;
            var sink = new RunSink
            {
                Requested = runRequested,
                SetUp = continues?.SetUp ?? SetUpCarriersOf(host),
                TolerateCollisions = tolerateCollisions,
                SkipCredit = cmd.SkippedInBaseline,
                OnFirstFailure = () =>
                {
                    guardFirst = MutantContext.GuardFiredCount != guardsAtStart;
                    bailed = true;
                    Volatile.Write(ref bailAt, Clock.NowMs(time));
                    BailOnFailure();
                },
                OnCaseStarting = (uid, _) =>
                {
                    Started(uid);
                    if (runCaseBudget.TryGetValue(uid, out var b))
                    {
                        inflight[uid] = (Clock.NowMs(time), b);
                    }
                },
                OnCaseFinished = uid =>
                {
                    inflight.TryRemove(uid, out _);
                    Finished(uid);
                },
                OnResult = uid =>
                {
                    // Multi-row theories: each row's result slides the case's window.
                    if (uid is not null && inflight.TryGetValue(uid, out var e))
                    {
                        inflight[uid] = (Clock.NowMs(time), e.Budget);
                    }

                    // A host that never says a test started still gets its budget, by wall clock from the first result.
                    lock (gate)
                    {
                        if (!begun)
                        {
                            begun = true;
                            Arm(runTimeoutMs);
                        }

                        if (!stopped)
                        {
                            WorkerProtocol.Heartbeat(ipc, time, ref prgLast, cmd.MutantId, 200);
                        }
                    }
                },
            };
            if (continues is not null)
            {
                sink.Continue(continues);
            }

            MutantContext.EnvelopeCeiling = cmd.EnvelopeCeiling; // arm the cooperative envelope guard (0 = off)
            // The woven deadline is armed from the start, paused: a host can report a case started after its body has
            // begun (xUnit, from its message thread), and a guarded wait entered before any deadline is armed holds no
            // token, so nothing would ever unwind it. Armed now, every wait holds the run's token, which the first start
            // resumes and a bail or overstay fires.
            lock (gate)
            {
                Arm(PausedMs);
            }
            using var wdStop = new CancellationTokenSource();
            var wd = Task.Run(async () =>
            {
                try
                {
                    long idleLast = 0, ticksLast = 0;
                    while (true)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(100), time, wdStop.Token).ConfigureAwait(false);
                        var now = Clock.NowMs(time);
                        // No test running: set-up, teardown or the gap between classes, which is not silence. A bail
                        // whose clean-up blocks is.
                        // Checked and written under the gate, so a start can't slip between them and be outdated.
                        lock (gate)
                        {
                            if (running.Count == 0 && !bailing && !stopped)
                            {
                                WorkerProtocol.Heartbeat(ipc, time, ref idleLast, $"{cmd.MutantId} {WorkerProtocol.IdleBeat}",
                                    500);
                            }

                            // How fast the mutant's code is running, for the spin watch. Under the gate too, so
                            // no line follows the run's result.
                            if (reportTicks && !stopped && now - ticksLast >= WorkerProtocol.TicksMs)
                            {
                                ticksLast = now;
                                WorkerProtocol.Ticks(ipc, cmd.MutantId, now, MutantContext.MutantTicks);
                            }
                        }

                        // After a clean first-failure bail, the run is already poisoned. If a sibling test, or a
                        // clean-up the cancel runs, is stuck in an uncancellable wait past BailUnwindGraceMs, emit the
                        // observed clean kill and exit now rather than riding a large budget into an outer silence kill.
                        var bailedAt = Volatile.Read(ref bailAt);
                        if (bailedAt >= 0 && !guardFirst && onOverstayExit is not null
                            && now - bailedAt >= BailUnwindGraceMs)
                        {
                            bool stillRunning;
                            lock (gate)
                            {
                                stillRunning = !stopped && (running.Count > 0 || bailing);
                                if (stillRunning)
                                {
                                    stopped = true;
                                }
                            }

                            if (stillRunning && !wdStop.IsCancellationRequested)
                            {
                                if (onOverstayExit(sink, bailed, guardFirst))
                                {
                                    exitProcess(WorkerExit.Overstay);
                                }
                                return;
                            }
                        }

                        foreach (var kv in inflight)
                        {
                            if (now - kv.Value.Start <= kv.Value.Budget)
                            {
                                continue;
                            }
                            // Overstayed: cooperative kill first (cancel the token + poison the
                            // woven deadline). If still stuck shortly after, the wait is native/
                            // uncancellable — exit so the orchestrator respawns instead
                            // of riding the mutant's total budget. Grace is verdict-neutral
                            // (hard-kill and coop kill both score Killed). Named first, so a hard kill is
                            // measured against this test's own time.
                            lock (gate)
                            {
                                if (stopped)
                                {
                                    return;
                                }

                                if (reportOverstay && !bailed)
                                {
                                    WorkerProtocol.Overstay(ipc, cmd.MutantId, kv.Key);
                                }
                            }
                            CancelOverstay();
                            await Task.Delay(
                                TimeSpan.FromMilliseconds(OverstayGraceMs),
                                time,
                                wdStop.Token).ConfigureAwait(false);
                            if (!wdStop.IsCancellationRequested)
                            {
                                lock (gate)
                                {
                                    if (stopped)
                                    {
                                        return;
                                    }

                                    stopped = true;
                                }

                                if (onOverstayExit is null || onOverstayExit(sink, bailed, guardFirst))
                                {
                                    exitProcess(WorkerExit.Overstay);
                                }
                            }

                            return;
                        }
                    }
                }
                catch (OperationCanceledException) { }
            });
            HostRunOutcome outcome = default;
            try
            {
                outcome = await host.RunTestsAsync(runUids, runTimeoutMs, failFast, sink, cts.Token, runCaseBudget);
            }
            catch (OperationCanceledException) { }
            finally
            {
                lock (gate)
                {
                    stopped = true;
                    MutantContext.DisarmDeadline();
                }
                MutantContext.EnvelopeCeiling = 0;
                wdStop.Cancel();
                await wd.ConfigureAwait(false);
            }
            // The run can end before the cancel reaches a token the host linked to this one, and the host then says
            // it wasn't cancelled.
            if (overstayed)
            {
                outcome = outcome with { CancelledOverride = true };
            }

            return (outcome, sink, cts.IsCancellationRequested, bailed, guardFirst);
        }

        bool OnDecidingOverstay(RunSink sink, bool wasBailed, bool wasGuardFirst)
        {
            // Claim completion ownership first so a losing completion path never alters shared run state
            // (ActiveId, deadline, carried exceptions) that a subsequent command could already own.
            if (!TryClaimRes())
            {
                return false;
            }

            if (!wasBailed || wasGuardFirst)
            {
                return true;
            }

            var (passed, failedCount, testMillis, firstUid, firstDetail, skippedCount, passedTestUids) =
                sink.Snapshot();
            if (failedCount <= 0 || firstUid is null)
            {
                return true;
            }

            MutantContext.ActiveId = 0;
            MutantContext.DisarmDeadline();
            var carried = CarriedExceptions.EndRun();
            var elapsedRunMs = time.GetElapsedTime(commandStarted).TotalMilliseconds;
            var reachValue = cmd.MutantId == 0 ? Reach.Ran : ReachOf(host, sink.SetUp, passedTestUids);
            var msgHash = firstDetail is { } msg ? WorkerProtocol.MessageHash(msg) : null;
            WriteResLine(passed, failedCount, isCancelled: false, isGuardKill: false, carried, elapsedRunMs,
                testMillis, firstUid, firstDetail, msgHash, skippedCount, passedTestUids.Length, reachValue,
                replay: null, workerExiting: true);
            return true;
        }

        var guardsBefore = MutantContext.GuardFiredCount;
        // A host that can drop a failure can't say which test collided, so its kill goes to the pass after the sweep.
        var tolerateCollisions = Collisions.Enabled && !host.FailFastMayDropFailure;
        var (outcome, rsink, tokenCancelled, bailed, guardFirst) = await RunOnce(
            uids, requestedUids, caseBudget, cmd.TimeoutMs, failFast: true, reportTicks: true, reportOverstay: true,
            onOverstayExit: OnDecidingOverstay, tolerateCollisions);
        if (Volatile.Read(ref resWritten) != 0)
        {
            return;
        }

        var testMs = rsink.TestMillis;
        // A fail-fast abort can tear the session down before the failing test's result
        // reaches the sink — the failure is dropped from BOTH the message stream and
        // (racily) the framework's verdict, which would score the mutant a spurious
        // SURVIVED (observed with TUnit --fail-fast). The airtight invariant: a genuine
        // survivor reports a pass (or, for a test that skips itself, a skip) for every
        // requested covering test. Any zero-failure run that ended
        // early is ambiguous -> re-run once without fail-fast for the definitive verdict
        // (rare, so the bail savings on kills are kept). A rerun that then outlives the
        // orchestrator's outer deadline is hard-killed and scored Killed — same as any
        // other stuck run.
        int requested = cmd.Tests.Count;
        if (host.FailFastMayDropFailure && requested > 0
            && outcome.CancelledOverride != true && !outcome.FrameworkSawFailure
            && rsink.Failed == 0 && rsink.AccountedTests < requested)
        {
            (outcome, rsink, tokenCancelled, bailed, guardFirst) = await RunOnce(
                uids, requestedUids, caseBudget, cmd.TimeoutMs, failFast: false, reportTicks: true,
                reportOverstay: true, onOverstayExit: OnDecidingOverstay);
            if (Volatile.Read(ref resWritten) != 0)
            {
                return;
            }

            testMs += rsink.TestMillis;
        }

        // Another process had the port a test asked for: run it again here, the mutant still active, inside what is
        // left of the run's budget, which the orchestrator's own limit is sized on.
        bool Undecided() => rsink is { Failed: 0, HasCollided: true } && !tokenCancelled
            && MutantContext.GuardFiredCount == guardsBefore;

        for (var retry = 1; retry <= CollisionRetries && Undecided(); retry++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(CollisionRetryDelayMs * retry), time);
            var left = cmd.TimeoutMs - (int)time.GetElapsedTime(commandStarted).TotalMilliseconds;
            if (left < CollisionRetryFloorMs)
            {
                break;
            }

            // Not fail-fast: a framework that stops at the next collision would leave the rest unanswered again.
            (outcome, rsink, tokenCancelled, bailed, guardFirst) = await RunOnce(
                rsink.Unanswered(uids), requestedUids, caseBudget, left, failFast: false, reportTicks: true,
                reportOverstay: true, onOverstayExit: OnDecidingOverstay, tolerateCollisions, continues: rsink);
            if (Volatile.Read(ref resWritten) != 0)
            {
                return;
            }

            testMs = rsink.TestMillis;
        }

        if (Undecided())
        {
            rsink.CountCollisions();
            bailed = true;
        }

        bool cancelled = (outcome.CancelledOverride ?? tokenCancelled) && !bailed;
        // FrameworkSawFailure: trust the framework's verdict even if the failing result
        // message was dropped by a fail-fast teardown.
        int failed = rsink.Failed > 0 ? rsink.Failed : outcome.FrameworkSawFailure ? 1 : 0;
        // A woven guard threw MutationTimeoutException during this run. A test that caught it
        // and passed proves nothing (and a host's own CancelledOverride, MTP's exit code, can
        // read "not cancelled" then): the run hit its deadline, so it is a timeout.
        if (failed == 0 && MutantContext.GuardFiredCount != guardsBefore)
        {
            cancelled = true;
        }
        // A failure only the framework saw (MTP's exit code, its message dropped) never reached the sink, so
        // OnFirstFailure didn't run and nothing bailed: any guard that fired in this run was the deadline's.
        if (failed > 0 && rsink.Failed == 0 && MutantContext.GuardFiredCount != guardsBefore)
        {
            guardFirst = true;
        }
        int carriedFrom = CarriedExceptions.EndRun();
        var runMs = time.GetElapsedTime(commandStarted).TotalMilliseconds;
        var guardKill = guardFirst && failed > 0 && !cancelled;
        var reach = cmd.MutantId == 0 ? Reach.Ran : ReachOf(host, rsink);
        var messageHash = rsink.FirstFailDetail is { } message ? WorkerProtocol.MessageHash(message) : null;

        bool WriteRes(CleanReplayOutcome? replay, bool workerExiting = false) =>
            EmitRes(rsink.Passed, failed, cancelled, guardKill, carriedFrom, runMs, testMs,
                rsink.FirstFailedUid, rsink.FirstFailDetail, messageHash, rsink.CreditedSkips, rsink.PassedTests,
                reach, replay, workerExiting);

        CleanReplayOutcome? cleanReplay = null;
        if (cmd.CleanReplay && cmd.MutantId != 0
            && failed > 0 && !cancelled && !guardKill && carriedFrom == 0
            && rsink.FirstFailedUid is { } killer)
        {
            var replayStarted = time.GetTimestamp();
            // Bound every replay step to the reader's inactivity window so a silent replay hang hits the
            // watchdog's overstay callback (which emits RES with F) before the orchestrator gives up on silence.
            var replayBudget = caseBudget.TryGetValue(killer, out var kb) && kb > RunCommand.NoBudget
                ? kb
                : cmd.TimeoutMs;
            if (cmd.InactivityMs > 0 && replayBudget > cmd.InactivityMs)
            {
                replayBudget = cmd.InactivityMs;
            }

            var replayBudgets = replayBudget > RunCommand.NoBudget
                ? new Dictionary<string, int>(StringComparer.Ordinal) { [killer] = replayBudget }
                : new Dictionary<string, int>(StringComparer.Ordinal);
            var replayUids = new[] { killer };
            var replayRequested = new HashSet<string>(StringComparer.Ordinal) { killer };

            bool OnReplayOverstay(RunSink sink, bool wasBailed, bool wasGuardFirst) => WriteRes(
                new CleanReplayOutcome(Passed: false, time.GetElapsedTime(replayStarted).TotalMilliseconds),
                workerExiting: true);

            async Task<(bool Passed, bool CleanKill)> RunKillerOnceAsync(int activeMutantId)
            {
                MutantContext.ActiveId = 0;
                host.PrepareRun();
                MutantContext.ActiveId = activeMutantId;
                CarriedExceptions.BeginRun(activeMutantId);
                try
                {
                    var stepGuardsBefore = MutantContext.GuardFiredCount;
                    var (rOutcome, rSink, rTokenCancelled, rBailed, rGuardFirst) = await RunOnce(
                        replayUids, replayRequested, replayBudgets, replayBudget, failFast: true, reportTicks: false,
                        reportOverstay: false, onOverstayExit: OnReplayOverstay);
                    if (Volatile.Read(ref resWritten) != 0)
                    {
                        return (false, false);
                    }

                    if (host.FailFastMayDropFailure
                        && rOutcome.CancelledOverride != true && !rOutcome.FrameworkSawFailure
                        && rSink.Failed == 0 && rSink.AccountedTests < 1)
                    {
                        (rOutcome, rSink, rTokenCancelled, rBailed, rGuardFirst) = await RunOnce(
                            replayUids, replayRequested, replayBudgets, replayBudget, failFast: false, reportTicks: false,
                            reportOverstay: false, onOverstayExit: OnReplayOverstay);
                        if (Volatile.Read(ref resWritten) != 0)
                        {
                            return (false, false);
                        }
                    }

                    bool rCancelled = (rOutcome.CancelledOverride ?? rTokenCancelled) && !rBailed;
                    int rFailed = rSink.Failed > 0 ? rSink.Failed : rOutcome.FrameworkSawFailure ? 1 : 0;
                    if (rFailed == 0 && MutantContext.GuardFiredCount != stepGuardsBefore)
                    {
                        rCancelled = true;
                    }

                    if (rFailed > 0 && rSink.Failed == 0 && MutantContext.GuardFiredCount != stepGuardsBefore)
                    {
                        rGuardFirst = true;
                    }

                    int rCarried = CarriedExceptions.EndRun();
                    bool rGuardKill = rGuardFirst && rFailed > 0 && !rCancelled;
                    bool stepPassed = rFailed == 0 && !rCancelled && rSink.AccountedTests >= 1;
                    bool stepCleanKill = rFailed > 0 && !rCancelled && !rGuardKill && rCarried == 0;
                    return (stepPassed, stepCleanKill);
                }
                catch (Exception)
                {
                    CarriedExceptions.EndRun();
                    return (false, false);
                }
                finally
                {
                    MutantContext.ActiveId = 0;
                }
            }

            bool rPassed;
            try
            {
                (rPassed, _) = await RunKillerOnceAsync(0);
                // A failing mutant that threw before cleaning up a [ThreadStatic] buffer leaves only this thread
                // corrupted, not process-wide state. Passing on a fresh thread rules out process-wide poisoning, but
                // an earlier mutant could have poisoned the old thread; re-running the mutant itself on another fresh
                // thread proves this mutant causes the failure from a clean state before accepting the kill.
                if (!rPassed && host.ResetExecutionThread())
                {
                    var (cleanOnFresh, _) = await RunKillerOnceAsync(0);
                    if (cleanOnFresh && host.ResetExecutionThread())
                    {
                        var (_, killedOnFresh) = await RunKillerOnceAsync(cmd.MutantId);
                        if (killedOnFresh)
                        {
                            host.ResetExecutionThread();
                            rPassed = true;
                        }
                    }
                }
            }
            catch (Exception)
            {
                rPassed = false;
            }
            finally
            {
                MutantContext.ActiveId = 0;
            }

            cleanReplay = new CleanReplayOutcome(rPassed,
                time.GetElapsedTime(replayStarted).TotalMilliseconds);
        }

        WriteRes(cleanReplay);
    }

    private static SetUpCarriers? SetUpCarriersOf(ITestHost host, TimeProvider? time = null) =>
        host.SetUpInFirstTest is { } declared ? new SetUpCarriers(declared, time) : null;

    // Whether the mutant's own point ran in this run, read once its tests are done.
    private static Reach ReachOf(ITestHost host, RunSink sink) => Reach.Of(
        MutantContext.ActiveReached,
        MutantContext.ReachedTests() is { } reached
            ? sink.PassedReach(FixtureCredit.Tests(host, sink.SetUp, reached))
            : null,
        MutantContext.ReachCapped);

    private static Reach ReachOf(ITestHost host, SetUpCarriers? setUp, IReadOnlyCollection<string> passedTestUids) =>
        Reach.Of(
            MutantContext.ActiveReached,
            MutantContext.ReachedTests() is { } reached
                ? RunSink.CountReach(passedTestUids, FixtureCredit.Tests(host, setUp, reached))
                : null,
            MutantContext.ReachCapped);

    /// <summary>For a host that counts its cases at discovery: a 0-case baseline would score everything Survived, so
    /// with none the worker dies before READY, naming <paramref name="host"/> on the line
    /// <see cref="WorkerPool.StartFailure"/> reads.</summary>
    public static void ExitIfNoCases(int count, string host, string testDll, TestSelection? selection)
    {
        if (count > 0)
        {
            return;
        }

        Console.Error.WriteLine($"{host} {WorkerExit.DiscoveredNoTests}{Path.GetFileName(testDll)}"
            + (selection is null ? "" : $" for {selection.Describe()}"));
        Environment.Exit(1);
    }
}

internal sealed class ThrowingTraceListener : System.Diagnostics.TraceListener
{
    public override void Fail(string? message) => throw new InvalidOperationException("Debug.Assert failed: " + message);
    public override void Fail(string? message, string? detail) => throw new InvalidOperationException(
            "Debug.Assert failed: " + message + " " + detail);
    public override void Write(string? message)
    {
    }
    public override void WriteLine(string? message)
    {
    }
}
