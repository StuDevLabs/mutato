using System.Reflection;
using Mutato;
using Xunit.Runner.Common;
using Xunit.Sdk;
using Xunit.v3;

namespace Mutato.Cli;

/// <summary>
/// The warm in-process xUnit v3 host (the framework adapter). Discovers the target
/// tests ONCE at construction; each RUN executes the covering cases with ActiveId
/// flipped in-process by <see cref="WarmHostLoop"/>. Isolated in its own type so its
/// xUnit references JIT only after the caller installs the resolver.
/// </summary>
internal sealed class XunitV3Host : ITestHost
{
    private readonly InProcessFrontController controller;
    private readonly ITestFrameworkDiscoveryOptions findOpts;
    private readonly ITestFrameworkExecutionOptions opts;
    private readonly Type[]? types;
    private readonly List<ITestCase> cases;
    private readonly Dictionary<string, ITestCase> byUid;

    private XunitV3Host(InProcessFrontController controller, ITestFrameworkDiscoveryOptions findOpts,
        ITestFrameworkExecutionOptions opts, Type[]? types, List<ITestCase> cases)
    {
        this.controller = controller;
        this.findOpts = findOpts;
        this.opts = opts;
        this.types = types;
        this.cases = cases;
        byUid = cases.ToDictionary(c => c.UniqueID);
    }

    public static async Task<XunitV3Host> CreateAsync(string testDll, string? testClass)
    {
        var testAsm = Assembly.LoadFrom(testDll);
        Type[]? types = null;
        if (testClass is not null)
        {
            types = new[]
            {
                testAsm.GetType(testClass) ?? throw new InvalidOperationException($"test class '{testClass}' not found")
            };
        }

        Xunit.TestContext.SetForInitialization(
            new NullSink(),
            diagnosticMessages: false,
            internalDiagnosticMessages: false);

        // Honour the suite's xunit.runner.json (ConfigReader auto-locates it beside the
        // assembly): suites with timing-sensitive tests rely on settings like
        // parallelizeTestCollections=false — running them with Empty() options
        // parallelizes collections and fails the baseline (seen on Brighter.Core).
        var asmConfig = new TestAssemblyConfiguration();
        ConfigReader_Json.Load(asmConfig, testDll);
        var configPath = Path.Combine(Path.GetDirectoryName(testDll)!, "xunit.runner.json");

        var framework = new XunitTestFramework();
        var controller = new InProcessFrontController(
            framework,
            testAsm,
            configFilePath: File.Exists(configPath) ? configPath : null);
        var findOpts = TestFrameworkOptions.ForDiscovery(asmConfig);
        var opts = TestFrameworkOptions.ForExecution(asmConfig);

        // discover ONCE
        var cases = new List<ITestCase>();
        await controller.Find(new NullSink(), findOpts, _ => true, new CancellationTokenSource(),
            types, (tc, _) =>
            {
                lock (cases)
                {
                    cases.Add(tc);
                }
                return new ValueTask<bool>(true);
            });

        // attribute coverage to the current test case (xUnit v3 ambient context)
        MutantContext.CurrentTestResolver = () => Xunit.TestContext.Current?.TestCase?.UniqueID;

        return new XunitV3Host(controller, findOpts, opts, types, cases);
    }

    public int TestCount => cases.Count;
    public bool CanRecheck => true;
    public bool FailFastMayDropFailure => false; // the bail is sink-driven; the failure is recorded first

    private string? NameOf(string? uid) =>
        uid is not null && byUid.TryGetValue(uid, out var c) ? c.TestCaseDisplayName : uid;

    // FindAndRun, not Run(cases): it executes in the runner's CANONICAL order (by
    // collection, as the standalone console runner would). Feeding the pre-discovered flat
    // list to Run() replays discovery-callback order, and order-sensitive suites (Brighter:
    // shared outbox/span state between serial tests) fail their baseline deterministically
    // under it.
    public async Task RunAllAsync(RunSink sink, CancellationToken ct)
    {
        // TestContext is an AsyncLocal: CreateAsync's SetForInitialization died with
        // CreateAsync's async flow, so each entry point re-establishes the ambient context
        // or the runner throws "Cannot get KeyValueStorage on the idle test context".
        Xunit.TestContext.SetForInitialization(
            new NullSink(),
            diagnosticMessages: false,
            internalDiagnosticMessages: false);
        await controller.FindAndRun(new XunitMessageSink(sink, NameOf), findOpts, opts, _ => true,
            new CancellationTokenSource(), types);
    }

    public async Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
        RunSink sink, CancellationToken ct)
    {
        Xunit.TestContext.SetForInitialization(
            new NullSink(),
            diagnosticMessages: false,
            internalDiagnosticMessages: false); // see RunAllAsync
        IReadOnlyCollection<ITestCase> run = cases;
        if (uids.Count > 0)
        {
            var sel = new List<ITestCase>(uids.Count);
            foreach (var u in uids)
            {
                if (byUid.TryGetValue(u, out var c))
                {
                    sel.Add(c);
                }
            }
            run = sel;
        }
        // Cooperative cancel through xUnit's pipeline source: the loop's token trips it (total
        // budget, bail, watchdog), xUnit stops scheduling further cases and (where the test
        // honours cancellation) unwinds — so the worker stays alive and no respawn is needed.
        // Linked rather than shared because xUnit can also cancel its own source on internal
        // failures; either way the verdict must read "cancelled".
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await controller.Run(new XunitMessageSink(sink, NameOf), opts, run, cts);
        }
        catch (OperationCanceledException) { }
        return new HostRunOutcome(CancelledOverride: cts.IsCancellationRequested);
    }
}

/// <summary>Cold entries for xUnit v3 suites — see <see cref="RunCold"/>.</summary>
internal static class XunitV3Worker
{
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
            types = new[]
            {
                testAsm.GetType(testClass) ?? throw new InvalidOperationException($"test class '{testClass}' not found")
            };
        }

        Xunit.TestContext.SetForInitialization(
            new NullSink(),
            diagnosticMessages: false,
            internalDiagnosticMessages: false);

        // Same config honouring as the warm host: a suite that pins
        // parallelizeTestCollections=false must get that cold too, or the cold verdict is
        // measuring a different suite than the baseline did.
        var asmConfig = new TestAssemblyConfiguration();
        ConfigReader_Json.Load(asmConfig, testDll);
        var configPath = Path.Combine(Path.GetDirectoryName(testDll)!, "xunit.runner.json");

        var framework = new XunitTestFramework();
        var controller = new InProcessFrontController(
            framework,
            testAsm,
            configFilePath: File.Exists(configPath) ? configPath : null);
        var findOpts = TestFrameworkOptions.ForDiscovery(asmConfig);
        var opts = TestFrameworkOptions.ForExecution(asmConfig);

        var cases = new List<ITestCase>();
        await controller.Find(new NullSink(), findOpts, _ => true, new CancellationTokenSource(),
            types, (tc, _) =>
            {
                lock (cases)
                {
                    cases.Add(tc);
                }
                return new ValueTask<bool>(true);
            });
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
        var deadlineMs = int.TryParse(Environment.GetEnvironmentVariable("MUTANT_DEADLINE_MS"), out var dl) && dl > 0
            ? dl
            : 0;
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
        RunSink sink = null!;
        sink = new RunSink
        {
            OnFirstFailure = () =>
            {
                try
                {
                    Console.Error.WriteLine("mutato: cold verdict — killed by "
                        + (sink.Failures.Count > 0 ? sink.Failures[0] : "a failing test"));
                    if (sink.FirstFailedUid is { } uid)
                    {
                        Console.Error.WriteLine(ColdVerdict.FormatKilledBy(uid, sink.FirstFailDetail));
                    }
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
            await controller.Run(new XunitMessageSink(
                sink,
                uid => uid is not null && nameOf.TryGetValue(uid, out var n) ? n : uid),
                opts, cases, cts);
        }
        catch (OperationCanceledException) { }
        finally
        {
            MutantContext.DisarmDeadline();
            wdStop.Cancel();
        }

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

/// <summary>Translates xUnit v3's message stream into the shared <see cref="RunSink"/>:
/// pass/fail counts, per-case timing, case lifecycle for the overstay watchdog, and
/// display-named failure diagnostics. Skips and other non-verdict results keep the timing
/// and heartbeat honest without touching the counts.</summary>
internal sealed class XunitMessageSink : IMessageSink
{
    private readonly RunSink sink;
    private readonly Func<string?, string?>? nameOf;

    public XunitMessageSink(RunSink sink, Func<string?, string?>? nameOf = null)
    {
        this.sink = sink;
        this.nameOf = nameOf;
    }

    public bool OnMessage(IMessageSinkMessage message)
    {
        if (message is ITestCaseStarting tcs)
        {
            sink.CaseStarting(tcs.TestCaseUniqueID);
        }
        else if (message is ITestCaseFinished tcf)
        {
            sink.CaseFinished(tcf.TestCaseUniqueID);
        }

        if (message is ITestPassed p)
        {
            sink.Result(p.TestCaseUniqueID, passed: true, (double)p.ExecutionTime * 1000.0, null);
        }
        else if (message is ITestFailed tf)
        {
            string detail;
            try
            {
                var name = nameOf?.Invoke(tf.TestCaseUniqueID) ?? tf.TestCaseUniqueID;
                detail = name + " — " + string.Join("|", tf.ExceptionTypes) + ": "
                    + (tf.Messages.Length > 0 ? tf.Messages[0].ReplaceLineEndings(" ¶ ") : "");
            }
            catch
            {
                detail = "(failure, details unavailable)";
            }
            sink.Result(tf.TestCaseUniqueID, passed: false, (double)tf.ExecutionTime * 1000.0, detail);
        }
        else if (message is ITestResultMessage rm) // skipped / not-run
        {
            sink.NonVerdict(rm.TestCaseUniqueID, (double)rm.ExecutionTime * 1000.0);
        }
        return true;
    }
}

internal sealed class NullSink : IMessageSink
{
    public bool OnMessage(IMessageSinkMessage message) => true;
}
