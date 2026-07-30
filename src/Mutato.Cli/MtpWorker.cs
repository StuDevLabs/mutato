using Mutato;
using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>
/// The framework-agnostic warm test host: hosts the target test assembly through
/// Microsoft.Testing.Platform (MTP) instead of one framework's internals, behind the
/// SAME stdin protocol as <see cref="XunitV3Worker"/> (READY / COVER / RUN / RES / BYE).
/// Each COVER/RUN builds and runs a fresh MTP application (re-discovery per run,
/// ~tens of ms — E16/E28-measured); results come from an IDataConsumer reading
/// TestNodeUpdateMessage; RUN scopes to the covering tests via the platform-level
/// --filter-uid option. Everything MTP-typed lives in Mutato.MtpDriver behind the
/// corlib-only Mutato.HostContract boundary; this loop is corlib + MutantContext.
/// With isolated=true (the promoted default for --host mtp) the driver is
/// constructed in a test-rooted AssemblyLoadContext where the SUITE's MTP wins the
/// bind — see <see cref="IsolatedMtpHost"/>; isolated=false is the legacy
/// default-context variant (--host mtp-inproc: mutato's MTP wins).
/// </summary>
internal static class MtpWorker
{
    public static async Task Run(string testDll, string? testClass, bool isolated = false)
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

        var driver = isolated ? IsolatedMtpHost.CreateDriver(testDll) : new global::Mutato.MtpDriver.MtpTestDriver(testDll);
        driver.Prime();
        MutantContext.CurrentTestResolver = driver.BuildCurrentTestResolver();

        ipc.WriteLine("READY 0 PRG");

        string? line;
        while ((line = Console.In.ReadLine()) is not null)
        {
            if (line == "BYE")
            {
                break;
            }

            // tunit-direct discoverability probe (#51): the orchestrator asks the (single)
            // coverage worker whether the fast direct host would be eligible for this suite, so
            // it can hint it at end of run. Answer with the direct host's own eligibility rules —
            // discovery only, no test run, no side effects. Works for the isolated host too:
            // the probe's discovery is pure reflection over the test assembly and finds
            // TUnit.Core via AppDomain.GetAssemblies(), which spans load contexts.
            if (line == "PROBE-DIRECT")
            {
                string? reason;
                try
                {
                    reason = await TUnitDirectWorker.ProbeEligibilityAsync(driver.TestAssembly, testClass);
                }
                catch (Exception ex) { reason = ex.GetType().Name; }
                ipc.WriteLine(reason is null ? "DIRECT-ELIGIBLE 1" : "DIRECT-ELIGIBLE 0");
                continue;
            }

            if (line.StartsWith("COVER "))
            {
                MutantContext.ActiveId = 0;
                MutantContext.ClearCoverage();
                MutantContext.Recording = true;
                // Throttled "PRG <completed>" heartbeats so the orchestrator can show
                // baseline progress (see XunitV3Worker's COVER for the convention).
                long coverLastPrg = 0;
                int coverDone = 0;
                var collector = new RunSink
                {
                    OnAnyResult = () =>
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
                await driver.RunAsync(testClass is null ? Array.Empty<string>() : driver.ClassFilterArgs(testClass), failFast: false, collector);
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
                    foreach (var (uid, ms) in collector.CaseMillis)
                    {
                        w.WriteLine($"{uid}\t{ms:F1}");
                    }
                }
                // Per-test max magnitude reported through the cooperative envelope guard.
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

                if (collector.Failures.Count > 0)   // diagnostics: why baseline isn't green
                {
                    File.WriteAllLines(covFile + ".fail", collector.Failures);
                }

                ipc.WriteLine($"COVERED {MutantContext.Coverage.Count} {collector.Passed} {collector.Failed}");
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
                var reSink = new RunSink { OnAnyResult = () => WorkerProtocol.Heartbeat(ipc, ref rePrg, ref reDone) };
                await driver.RunAsync(testClass is null ? Array.Empty<string>() : driver.ClassFilterArgs(testClass), failFast: false, reSink);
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
            // The platform --timeout is the mutant's TOTAL budget; on top of it a per-test
            // overstay watchdog (below) kills a hang at its OWN budget — so a slow sibling
            // covering test can't stretch a hang out to the ceiling (as the xUnit host does).
            var parts = line.Split('\t');
            var head = parts[0].Split(' ');
            int id = int.Parse(head[1]);
            int timeoutMs = head.Length > 2 ? int.Parse(head[2]) : 30000;
            double envelopeCeiling = head.Length > 4 ? double.Parse(head[4]) : 0;
            var runArgs = new List<string>();
            var caseBudget = new Dictionary<string, int>();
            if (parts.Length > 1)
            {
                runArgs.Add("--filter-uid");
                for (int i = 1; i < parts.Length; i++)
                {
                    var f = parts[i].Split('\u001f');
                    runArgs.Add(f[0]);
                    if (f.Length > 1 && int.TryParse(f[1], out var b))
                    {
                        caseBudget[f[0]] = b;
                    }
                }
            }
            // Cooperative cancellation: MTP's RunAsync takes no token, but the platform's
            // built-in --timeout option arms its OWN cancellation source (the same token
            // Ctrl+C trips, flowing into the framework adapters) — and since we build a
            // fresh app per RUN, it can carry this mutant's adaptive budget. A run that
            // blows the budget is cancelled in-process and RunAsync returns exit code 3
            // (test session aborted) with the worker still warm — no hard-kill, no respawn.
            // Truly-stuck native waits still ignore the token and ride the orchestrator's
            // outer timeout, exactly like the xUnit host.
            runArgs.Add("--timeout");
            runArgs.Add((timeoutMs / 1000.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "s");
            MutantContext.ActiveId = id;
            // Bail on first failure: ONE failing covering test kills the mutant, so the
            // remaining covering tests are pure waste. Two levers, framework-permitting:
            // the driver's fail-fast option stops the session (cuts TEST-side time), and
            // poisoning the woven deadline makes tests already in flight throw at their
            // next checkpoint (cuts MUTATED-CODE time). `bailed` keeps the RES
            // cancelled-flag honest — a bail is a normal kill, not a coop-timeout.
            // Throttled PRG heartbeats on test completion -> orchestrator hard-kills on
            // INACTIVITY (silence) instead of waiting out the full total budget.
            long lastPrg = 0;
            void Heartbeat()
            {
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
            async Task<(int rc, RunSink sink, bool bailed)> RunOnce(bool failFast)
            {
                bool bailed = false;
                // Per-test watchdog: each covering test carries its OWN budget (from its
                // baseline). A hang is the CURRENT test overstaying — detectable in ~1s even
                // when the mutant is also covered by legitimately slow tests. Fed by the
                // collector's in-progress/terminal TestNode messages (mirrors the xUnit host).
                var inflight = new System.Collections.Concurrent.ConcurrentDictionary<string, (long start, int budget)>();
                var sink = new RunSink
                {
                    OnFirstFailure = () => { bailed = true; MutantContext.ArmDeadline(1); },
                    OnAnyResult = Heartbeat,
                    OnCaseStarting = uid => { if (caseBudget.TryGetValue(uid, out var b)) { inflight[uid] = (Environment.TickCount64, b); } },
                    OnCaseFinished = uid => inflight.TryRemove(uid, out _),
                };
                MutantContext.EnvelopeCeiling = envelopeCeiling;   // arm the cooperative envelope guard (0 = off)
                MutantContext.ArmDeadline(timeoutMs);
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
                                // Overstayed: poison the woven deadline (the cooperative kill —
                                // MTP's RunAsync takes no token). If still stuck shortly after,
                                // the wait is native/uncancellable — exit so the orchestrator
                                // respawns (~0.13s) instead of riding the mutant's total budget.
                                // Grace is verdict-neutral (hard-kill and coop kill both score Killed).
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
                int rc = 0;
                try
                {
                    rc = await driver.RunAsync(runArgs.ToArray(), failFast, sink);
                }
                catch (Exception) { }
                finally { MutantContext.DisarmDeadline(); MutantContext.EnvelopeCeiling = 0; wdStop.Cancel(); }
                return (rc, sink, bailed);
            }
            var (rc, rsink, bailed) = await RunOnce(failFast: true);
            // A fail-fast abort can tear the session down before the failing test's
            // result reaches our consumer — the failure is dropped from BOTH the message
            // stream and (racily) the exit code, which would score the mutant a spurious
            // SURVIVED (observed with TUnit --fail-fast). The airtight invariant: a
            // genuine survivor PASSES every requested covering test. Any zero-failure
            // run that ended early is ambiguous -> re-run once without fail-fast for the
            // definitive verdict (rare, so the bail savings on kills are kept). A rerun
            // that then outlives the orchestrator's outer deadline is hard-killed and
            // scored Killed — same as any other stuck run.
            int requested = parts.Length - 1;
            if (requested > 0 && rc != 2 && rc != 3 && rsink.Failed == 0 && rsink.Passed < requested)
            {
                (rc, rsink, bailed) = await RunOnce(failFast: false);
            }

            bool cancelled = rc == 3 && !bailed;   // ExitCodes.TestSessionAborted (--timeout / Ctrl+C)
            // rc 2 = AtLeastOneTestFailed: trust it even if the failing result message
            // was dropped by a fail-fast teardown.
            int failed = rsink.Failed > 0 ? rsink.Failed : rc == 2 ? 1 : 0;
            ipc.WriteLine($"RES {id} {rsink.Passed} {failed} {(cancelled ? 1 : 0)}");
        }
    }
}

/// <summary>Host-side results sink: outcome counts, per-case durations (adaptive
/// timeout input), and first-failure diagnostics — the MTP host's twin of
/// CountingSink, fed by the driver's collector through the corlib-only
/// IMutatoRunSink boundary (so it works identically whether the driver lives in
/// the default or the isolated load context).</summary>
internal sealed class RunSink : IMutatoRunSink
{
    public int Passed, Failed;
    public readonly List<string> Failures = new();
    /// <summary>Test node uid -> total execution milliseconds (for adaptive timeouts).</summary>
    public readonly Dictionary<string, double> CaseMillis = new();
    /// <summary>Invoked on the first non-passed result (failed/error/timeout). Set by
    /// mutant RUNs to bail early (one failure = killed); COVER leaves it null — the
    /// baseline must run everything.</summary>
    public Action? OnFirstFailure;
    /// <summary>Invoked on every test result — the RUN progress heartbeat.</summary>
    public Action? OnAnyResult;
    /// <summary>Test-node lifecycle hooks — feed the per-test overstay watchdog. Starting
    /// fires on the in-progress TestNode update; finished on any terminal state.</summary>
    public Action<string>? OnCaseStarting, OnCaseFinished;

    public void CaseStarting(string uid) => OnCaseStarting?.Invoke(uid);
    public void CaseFinished(string uid) => OnCaseFinished?.Invoke(uid);

    public void Result(string uid, bool passed, double millis, string? failDetail)
    {
        bool firstFailure;
        lock (this)
        {
            if (passed)
            {
                Passed++;
            }
            else
            {
                Failed++;
            }

            firstFailure = !passed && Failed == 1;
            if (millis >= 0)
            {
                CaseMillis[uid] = CaseMillis.GetValueOrDefault(uid) + millis;
            }

            if (failDetail is not null && Failures.Count < 25)
            {
                Failures.Add(failDetail);
            }
        }
        if (firstFailure)
        {
            OnFirstFailure?.Invoke();
        }

        OnAnyResult?.Invoke();
    }
}
