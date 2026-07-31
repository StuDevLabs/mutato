using System.Reflection;
using Mutato;
using Xunit.Runner.Common;
using Xunit.Sdk;
using Xunit.v3;

namespace Mutato.Cli;

/// <summary>
/// The warm in-process xUnit v3 host (the framework adapter). Discovers the target
/// tests ONCE, then over stdin: COVER records per-mutant coverage, RUN executes the
/// covering cases for one mutant with ActiveId flipped in-process. Isolated in its
/// own type so its xUnit references JIT only after the caller installs the resolver.
/// A different framework (TUnit/MTP, xUnit v2) would be a sibling adapter behind the
/// same COVER/RUN protocol.
/// </summary>
internal static class XunitV3Worker
{
    public static async Task Run(string testDll, string? testClass)
    {
        MutantContext.HostActive = true;   // user hooks (MutationTesting.IsActive) light up
        var ipc = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        Console.SetOut(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });

        // A mutated Debug.Assert would FailFast and kill the warm host; make it throw.
        if (Environment.GetEnvironmentVariable("MUTATE_NO_ASSERT_LISTENER") != "1")
        {
            System.Diagnostics.Trace.Listeners.Clear();
            System.Diagnostics.Trace.Listeners.Add(new ThrowingTraceListener());
        }

        var testAsm = Assembly.LoadFrom(testDll);
        Type[]? types = null;
        if (testClass is not null)
        {
            types = new[] { testAsm.GetType(testClass) ?? throw new InvalidOperationException($"test class '{testClass}' not found") };
        }

        Xunit.TestContext.SetForInitialization(new NullSink(), diagnosticMessages: false, internalDiagnosticMessages: false);

        // Honour the suite's xunit.runner.json (ConfigReader auto-locates it beside the
        // assembly): suites with timing-sensitive tests rely on settings like
        // parallelizeTestCollections=false — running them with Empty() options
        // parallelizes collections and fails the baseline (seen on Brighter.Core).
        var asmConfig = new TestAssemblyConfiguration();
        ConfigReader_Json.Load(asmConfig, testDll);
        var configPath = Path.Combine(Path.GetDirectoryName(testDll)!, "xunit.runner.json");

        var framework = new XunitTestFramework();
        var controller = new InProcessFrontController(framework, testAsm, configFilePath: File.Exists(configPath) ? configPath : null);
        var findOpts = TestFrameworkOptions.ForDiscovery(asmConfig);
        var opts = TestFrameworkOptions.ForExecution(asmConfig);

        // discover ONCE
        var cases = new List<ITestCase>();
        await controller.Find(new NullSink(), findOpts, _ => true, new CancellationTokenSource(),
            types, (tc, _) => { lock (cases) { cases.Add(tc); } return new ValueTask<bool>(true); });
        var byUid = cases.ToDictionary(c => c.UniqueID);

        // attribute coverage to the current test case (xUnit v3 ambient context)
        MutantContext.CurrentTestResolver = () => Xunit.TestContext.Current?.TestCase?.UniqueID;

        ipc.WriteLine($"READY {cases.Count} PRG");

        string? line;
        while ((line = Console.In.ReadLine()) is not null)
        {
            if (line == "BYE")
            {
                break;
            }

            if (line.StartsWith("COVER "))
            {
                MutantContext.ActiveId = 0;
                MutantContext.ClearCoverage();
                MutantContext.Recording = true;
                // Throttled "PRG <completed>" heartbeats — same channel the mutant RUNs
                // use, but the payload is a completed-CASE count so the orchestrator can
                // show baseline progress against READY's case total (OnResult would count
                // theory ROWS and overshoot it).
                long coverLastPrg = 0;
                int coverDone = 0;
                var sink = new CountingSink
                {
                    NameOf = uid => uid is not null && byUid.TryGetValue(uid, out var c) ? c.TestCaseDisplayName : uid,
                    OnCaseFinished = _ =>
                    {
                        var n = Interlocked.Increment(ref coverDone);
                        var now = Environment.TickCount64;
                        var seen = Interlocked.Read(ref coverLastPrg);
                        if (now - seen >= 500 && Interlocked.CompareExchange(ref coverLastPrg, now, seen) == seen)
                        {
                            lock (ipc)
                            {
                                ipc.WriteLine($"PRG {n}");
                            }
                        }
                    },
                };
                // FindAndRun, not Run(cases): it executes in the runner's CANONICAL
                // order (by collection, as the standalone console runner would). Feeding
                // the pre-discovered flat list to Run() replays discovery-callback order,
                // and order-sensitive suites (Brighter: shared outbox/span state between
                // serial tests) fail their baseline deterministically under it.
                await controller.FindAndRun(sink, findOpts, opts, _ => true, new CancellationTokenSource(), types);
                MutantContext.Recording = false;
                var covFile = line.Substring(6);
                using (var w = new StreamWriter(covFile))
                {
                    foreach (var (mid, uids) in MutantContext.Coverage)
                    {
                        w.WriteLine($"{mid}\t{string.Join("\t", uids)}");
                    }
                }
                // Per-case baseline durations -> adaptive per-mutant timeout.
                using (var w = new StreamWriter(covFile + ".time"))
                {
                    foreach (var (uid, ms) in sink.CaseMillis)
                    {
                        w.WriteLine($"{uid}\t{ms:F1}");
                    }
                }
                // Per-test max magnitude reported through the cooperative envelope guard
                // (only non-empty when the target's tests installed an adapter, e.g. the
                // GuardedTimeProvider) -> per-mutant budget ceiling.
                var budgets = MutantContext.EnvelopeBaseline();
                if (budgets.Count > 0)
                {
                    using (var w = new StreamWriter(covFile + ".budget"))
                    {
                        foreach (var (uid, v) in budgets)
                        {
                            w.WriteLine($"{uid}\t{v:F1}");
                        }
                    }
                }

                if (sink.Failures.Count > 0)   // diagnostics: why baseline isn't green
                {
                    File.WriteAllLines(covFile + ".fail", sink.Failures);
                }

                ipc.WriteLine($"COVERED {MutantContext.Coverage.Count} {sink.Passed} {sink.Failed}");
                continue;
            }

            // RECHECK <covfile> — the SECOND unmutated pass (#170). Identical to COVER except its
            // coverage lands in a separate file, so the orchestrator can diff the two passes: a
            // mutant covered in pass 1 but absent in pass 2 sits in code that only runs on FIRST
            // TOUCH (a static memo, a Lazy<T>, one-time registration), and no warm worker that has
            // already run another mutant can honestly evaluate it — it belongs in a cold one-shot.
            // The pass/fail counts double as an in-process idempotence check on the suite itself:
            // a suite that cannot survive being run twice in one process makes every warm verdict
            // suspect, and also makes this diff meaningless (a test that failed early in pass 2
            // never reached the code whose absence we would otherwise read as "first touch only").
            if (line.StartsWith("RECHECK "))
            {
                MutantContext.ActiveId = 0;
                MutantContext.ClearCoverage();
                MutantContext.Recording = true;
                long rePrg = 0; int reDone = 0;
                var reSink = new CountingSink { OnCaseFinished = _ => WorkerProtocol.Heartbeat(ipc, ref rePrg, ref reDone) };
                await controller.FindAndRun(reSink, findOpts, opts, _ => true, new CancellationTokenSource(), types);
                MutantContext.Recording = false;
                WorkerProtocol.WriteRecheck(line.Substring(8), reSink.Failures);
                ipc.WriteLine($"RECHECKED {MutantContext.Coverage.Count} {reSink.Passed} {reSink.Failed}");
                continue;
            }

            if (!line.StartsWith("RUN "))
            {
                continue;
            }
            // "RUN <id> <timeoutMs> <inactivityMs> <envelopeCeiling>\t<uid[ perTestBudgetMs]>..."
            var parts = line.Split('\t');
            var head = parts[0].Split(' ');
            int id = int.Parse(head[1]);
            int timeoutMs = head.Length > 2 ? int.Parse(head[2]) : 30000;
            double envelopeCeiling = head.Length > 4 ? double.Parse(head[4]) : 0;
            IReadOnlyCollection<ITestCase> run = cases;
            var caseBudget = new Dictionary<string, int>();
            if (parts.Length > 1)
            {
                var sel = new List<ITestCase>(parts.Length - 1);
                for (int i = 1; i < parts.Length; i++)
                {
                    var f = parts[i].Split('\u001f');
                    if (!byUid.TryGetValue(f[0], out var c))
                    {
                        continue;
                    }

                    sel.Add(c);
                    if (f.Length > 1 && int.TryParse(f[1], out var b))
                    {
                        caseBudget[f[0]] = b;
                    }
                }
                run = sel;
            }
            MutantContext.ActiveId = id;
            MutantContext.EnvelopeCeiling = envelopeCeiling;   // arm the cooperative envelope guard (0 = off)
            // Cooperative cancel: a hung mutant trips the token; xUnit stops the
            // pipeline and (where the test honours cancellation) unwinds — so the
            // worker stays alive and no respawn is needed. Truly-stuck (native
            // uncancellable) runs never return here; the orchestrator's outer
            // timeout then hard-kills + respawns.
            // Deadline checkpoint: arm the SAME budget on the woven LoopStep/GuardStack
            // checkpoints, so a mutant that spins / progresses too slowly (and never
            // observes the cancellation token) is killed in-process at the deadline
            // instead of running to the outer timeout + respawn.
            using var cts = new CancellationTokenSource(timeoutMs);
            MutantContext.ArmDeadline(timeoutMs);
            // Bail on first failure: ONE failing covering test kills the mutant, so the
            // remaining covering tests are pure waste. Cancel the pipeline (xUnit stops
            // scheduling further cases) and poison the woven deadline so tests already
            // in flight on parallel collections die at their next checkpoint instead of
            // running out. `bailed` keeps the RES cancelled-flag honest — a bail is a
            // normal kill, not a coop-timeout.
            bool bailed = false;
            // Stream throttled PRG heartbeats on test completion so the orchestrator can
            // hard-kill on INACTIVITY (a hang = silence) instead of the full total budget.
            long lastPrg = 0;
            // Per-test watchdog: each covering test carries its OWN budget (from its
            // baseline). A hang is the CURRENT test overstaying that budget — detectable
            // in ~1s even when the mutant is also covered by legitimately slow tests.
            var inflight = new System.Collections.Concurrent.ConcurrentDictionary<string, (long start, int budget)>();
            var rsink = new CountingSink
            {
                OnFirstFailure = () => { bailed = true; cts.Cancel(); MutantContext.ArmDeadline(1); },
                OnCaseStarting = uid => { if (caseBudget.TryGetValue(uid, out var b)) { inflight[uid] = (Environment.TickCount64, b); } },
                OnCaseFinished = uid => inflight.TryRemove(uid, out _),
                OnResult = uid =>
                {
                    // Multi-row theories: each row's result slides the case's window.
                    if (uid is not null && inflight.TryGetValue(uid, out var e))
                    {
                        inflight[uid] = (Environment.TickCount64, e.budget);
                    }

                    var now = Environment.TickCount64;
                    var seen = Interlocked.Read(ref lastPrg);
                    if (now - seen >= 200 && Interlocked.CompareExchange(ref lastPrg, now, seen) == seen)
                    {
                        lock (ipc)
                        {
                            ipc.WriteLine($"PRG {id}");
                        }
                    }
                }
            };
            using var wdStop = new CancellationTokenSource();
            var watchdog = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        await Task.Delay(100, wdStop.Token).ConfigureAwait(false);
                        var now = Environment.TickCount64;
                        foreach (var kv in inflight)
                        {
                            if (now - kv.Value.start <= kv.Value.budget)
                            {
                                continue;
                            }
                            // Overstayed: try the cooperative kill (token + poisoned woven
                            // deadline). If the run is still stuck shortly after, the wait
                            // is native/uncancellable — exit so the orchestrator respawns
                            // (cheap) instead of waiting out the mutant's total budget.
                            // Grace is verdict-neutral (hard-kill and coop kill both score
                            // Killed) — a premature exit only costs a ~0.13s respawn.
                            cts.Cancel();
                            MutantContext.ArmDeadline(1);
                            await Task.Delay(500).ConfigureAwait(false);
                            if (!wdStop.IsCancellationRequested)
                            {
                                Environment.Exit(87);
                            }

                            return;
                        }
                    }
                }
                catch (OperationCanceledException) { }
            });
            try
            {
                await controller.Run(rsink, opts, run, cts);
            }
            catch (OperationCanceledException) { }
            finally { MutantContext.DisarmDeadline(); MutantContext.EnvelopeCeiling = 0; wdStop.Cancel(); }
            ipc.WriteLine($"RES {id} {rsink.Passed} {rsink.Failed} {(cts.IsCancellationRequested && !bailed ? 1 : 0)}");
        }
    }

    /// <summary>
    /// The cold one-shot: replay the WHOLE suite once in a fresh process with the mutant already
    /// active (MutantContext's cctor reads MUTANT_ACTIVE_ID) and exit with the verdict in the exit
    /// code. Used instead of a bare <c>dotnet exec tests.dll</c> so mutato is IN the loop for the
    /// two things a bare exec cannot do:
    /// <list type="bullet">
    /// <item>bail on the first failure — the mutant is dead the moment one test fails, and on Polly
    /// that lands 0.19s into a run the orchestrator otherwise waited 41s for;</item>
    /// <item>notice silence — a mutant parked in an uncancellable wait (a raw
    /// <c>ManualResetEvent.WaitOne()</c> in test code) executes no IL, so no woven checkpoint can
    /// fire, and the process still burns background CPU so idleness detects nothing either.</item>
    /// </list>
    /// Verdict is the exit code (see <see cref="ColdVerdict"/>) because a one-shot has no IPC peer.
    /// </summary>
    public static async Task<int> RunCold(string testDll, string? testClass)
    {
        // Deliberately NOT setting MutantContext.HostActive: a cold subprocess advertises itself
        // through MUTANT_ACTIVE_ID (which MutationTesting.IsActive already reads), so setting it
        // would be a no-op that implied this process is a warm host. Same as VsTestWorker.RunCold.

        // A mutated Debug.Assert would FailFast, which reports as a crash rather than the test
        // failure it really is; make it throw (same reason as the warm host).
        if (Environment.GetEnvironmentVariable("MUTATE_NO_ASSERT_LISTENER") != "1")
        {
            System.Diagnostics.Trace.Listeners.Clear();
            System.Diagnostics.Trace.Listeners.Add(new ThrowingTraceListener());
        }

        var testAsm = Assembly.LoadFrom(testDll);
        Type[]? types = null;
        if (testClass is not null)
        {
            types = new[] { testAsm.GetType(testClass) ?? throw new InvalidOperationException($"test class '{testClass}' not found") };
        }

        Xunit.TestContext.SetForInitialization(new NullSink(), diagnosticMessages: false, internalDiagnosticMessages: false);

        // Same config honouring as the warm host: a suite that pins
        // parallelizeTestCollections=false must get that cold too, or the cold verdict is
        // measuring a different suite than the baseline did.
        var asmConfig = new TestAssemblyConfiguration();
        ConfigReader_Json.Load(asmConfig, testDll);
        var configPath = Path.Combine(Path.GetDirectoryName(testDll)!, "xunit.runner.json");

        var framework = new XunitTestFramework();
        var controller = new InProcessFrontController(framework, testAsm, configFilePath: File.Exists(configPath) ? configPath : null);
        var findOpts = TestFrameworkOptions.ForDiscovery(asmConfig);
        var opts = TestFrameworkOptions.ForExecution(asmConfig);

        var cases = new List<ITestCase>();
        await controller.Find(new NullSink(), findOpts, _ => true, new CancellationTokenSource(),
            types, (tc, _) => { lock (cases) { cases.Add(tc); } return new ValueTask<bool>(true); });
        if (cases.Count == 0)
        {
            // The baseline discovered tests from this same deployment, so an empty cold discovery
            // means the mutant broke discovery itself — a kill, not an error.
            return ColdVerdict.DiscoveryEmpty;
        }

        var nameOf = new Dictionary<string, string>();
        foreach (var tc in cases)
        {
            nameOf[tc.UniqueID] = tc.TestCaseDisplayName;
        }

        // MutantContext's cctor already armed the WOVEN deadline off MUTANT_DEADLINE_MS; mirror the
        // same budget onto the pipeline token so xUnit also stops scheduling further cases.
        var deadlineMs = int.TryParse(Environment.GetEnvironmentVariable("MUTANT_DEADLINE_MS"), out var dl) && dl > 0 ? dl : 0;
        using var cts = deadlineMs > 0 ? new CancellationTokenSource(deadlineMs) : new CancellationTokenSource();

        // Bail on first failure by EXITING, not by cancelling. A warm lane cancels because it must
        // survive to run the next mutant; a one-shot exists only to decide this one, and the moment a
        // test fails that is decided (the baseline is verified green, so a failure is a kill).
        //
        // Cancel-and-unwind is actively wrong here, on two counts learned the hard way on Polly:
        //   * it cannot end the run. Cancellation stops xUnit SCHEDULING new cases but cannot abort an
        //     in-flight one, and the mutants that matter park a test in an uncancellable wait — so
        //     controller.Run never returns and the bail saves nothing.
        //   * poisoning the woven deadline (ArmDeadline(1)) to hurry in-flight tests along makes every
        //     later checkpoint throw. Fine in a warm lane running only the covering tests; in a
        //     RESILIENCE library's full suite it feeds the retry strategies, and mutants that used to
        //     die immediately instead ground on to the hard kill.
        // Failed++ happens before OnFirstFailure fires, so Failures[0] is already populated here.
        long lastResult = Environment.TickCount64;
        var inflight = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
        CountingSink sink = null!;
        sink = new CountingSink
        {
            NameOf = uid => uid is not null && nameOf.TryGetValue(uid, out var n) ? n : uid,
            OnFirstFailure = () =>
            {
                try
                {
                    Console.Error.WriteLine("mutato: cold verdict — killed by "
                        + (sink.Failures.Count > 0 ? sink.Failures[0] : "a failing test"));
                    Console.Error.Flush();
                }
                catch { /* the exit code is the verdict; diagnostics are best-effort */ }
                Environment.Exit(ColdVerdict.TestFailed);
            },
            OnCaseStarting = uid => inflight[uid] = 0,
            OnCaseFinished = uid => inflight.TryRemove(uid, out _),
            OnResult = _ => Interlocked.Exchange(ref lastResult, Environment.TickCount64),
        };

        // Stall guard: silence is the only signal a parked-thread hang gives off. Sized by the
        // orchestrator off the slowest baseline test (0 = off, when it has no timings to size from).
        var stallMs = int.TryParse(Environment.GetEnvironmentVariable("MUTANT_STALL_MS"), out var st) && st > 0 ? st : 0;
        using var wdStop = new CancellationTokenSource();
        var watchdog = stallMs <= 0 ? Task.CompletedTask : Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(250, wdStop.Token).ConfigureAwait(false);
                    if (Environment.TickCount64 - Interlocked.Read(ref lastResult) <= stallMs)
                    {
                        continue;
                    }
                    // Name what we were waiting on: this line is the whole diagnostic for a hang that
                    // would otherwise report as an anonymous hard kill.
                    var stuck = inflight.Keys.Select(u => nameOf.GetValueOrDefault(u, u)).Take(3).ToArray();
                    Console.Error.WriteLine($"mutato: cold run stalled — no test completed for {stallMs} ms"
                        + (stuck.Length > 0 ? "; in flight: " + string.Join(", ", stuck) : " (nothing in flight)"));
                    Console.Error.Flush();
                    // Straight out, for the same reason the first-failure bail exits: nothing here is
                    // salvageable, and the wait that got us stuck is by definition one that a
                    // cancellation cannot reach. Verdict-neutral — a stall scores Killed either way.
                    Environment.Exit(ColdVerdict.Stalled);
                    return;
                }
            }
            catch (OperationCanceledException) { }
        });

        try
        {
            await controller.Run(sink, opts, cases, cts);
        }
        catch (OperationCanceledException) { }
        finally { MutantContext.DisarmDeadline(); wdStop.Cancel(); }

        // Normally unreachable for a failing mutant — OnFirstFailure exits the process — so this is
        // the backstop for a failure reported without going through that hook.
        if (sink.Failed > 0)
        {
            return ColdVerdict.TestFailed;
        }

        // Cancelled without a failure = the deadline elapsed mid-suite. NOT a clean green: the
        // suite never finished, so it must not be reported as a survivor.
        return cts.IsCancellationRequested ? ColdVerdict.Incomplete : ColdVerdict.Survived;
    }
}

internal sealed class CountingSink : IMessageSink
{
    public int Passed, Failed;
    public readonly List<string> Failures = new();
    /// <summary>Test-case UniqueID -> total execution milliseconds (for adaptive timeouts).</summary>
    public readonly Dictionary<string, double> CaseMillis = new();
    /// <summary>Invoked on the first failed test. Set by mutant RUNs to bail early
    /// (one failure = killed); COVER leaves it null — the baseline must run everything.
    /// May fire more than once under parallel collections, so it must be idempotent.</summary>
    public Action? OnFirstFailure;
    /// <summary>Invoked on every test result (with the case uid) — the RUN progress heartbeat.</summary>
    public Action<string?>? OnResult;
    /// <summary>Optional case-uid → display-name mapping for failure diagnostics.</summary>
    public Func<string?, string?>? NameOf;
    /// <summary>Test-case lifecycle hooks — feed the per-test overstay watchdog.</summary>
    public Action<string>? OnCaseStarting, OnCaseFinished;
    public bool OnMessage(IMessageSinkMessage message)
    {
        if (message is ITestCaseStarting tcs)
        {
            OnCaseStarting?.Invoke(tcs.TestCaseUniqueID);
        }
        else if (message is ITestCaseFinished tcf)
        {
            OnCaseFinished?.Invoke(tcf.TestCaseUniqueID);
        }

        if (message is ITestResultMessage rm)
        {
            var uid = rm.TestCaseUniqueID;
            if (uid is not null)
            {
                CaseMillis[uid] = CaseMillis.GetValueOrDefault(uid) + (double)rm.ExecutionTime * 1000.0;
            }

            OnResult?.Invoke(uid);
        }
        if (message is ITestPassed)
        {
            Passed++;
        }
        else if (message is ITestFailed tf)
        {
            Failed++;
            if (Failures.Count < 25)
            {
                try
                {
                    var name = NameOf?.Invoke(tf.TestCaseUniqueID) ?? tf.TestCaseUniqueID ?? "?";
                    Failures.Add(name + " — " + string.Join("|", tf.ExceptionTypes) + ": "
                        + (tf.Messages.Length > 0 ? tf.Messages[0].ReplaceLineEndings(" ¶ ") : ""));
                }
                catch { Failures.Add("(failure, details unavailable)"); }
            }

            if (Failed == 1)
            {
                OnFirstFailure?.Invoke();
            }
        }
        return true;
    }
}

internal sealed class NullSink : IMessageSink
{
    public bool OnMessage(IMessageSinkMessage message) => true;
}

internal sealed class ThrowingTraceListener : System.Diagnostics.TraceListener
{
    public override void Fail(string? message) => throw new InvalidOperationException("Debug.Assert failed: " + message);
    public override void Fail(string? message, string? detail) => throw new InvalidOperationException("Debug.Assert failed: " + message + " " + detail);
    public override void Write(string? message)
    {
    }
    public override void WriteLine(string? message)
    {
    }
}
