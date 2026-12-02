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
    private readonly Func<ITestCase, bool> filter;
    private readonly Type[]? types;
    private readonly List<ITestCase> cases;
    private readonly Dictionary<string, ITestCase> byUid;
    private readonly TestAssemblyConfiguration config;

    private XunitV3Host(InProcessFrontController controller, ITestFrameworkDiscoveryOptions findOpts,
        ITestFrameworkExecutionOptions opts, Func<ITestCase, bool> filter, Type[]? types, List<ITestCase> cases,
        TestAssemblyConfiguration config)
    {
        this.controller = controller;
        this.config = config;
        this.findOpts = findOpts;
        this.opts = opts;
        this.filter = filter;
        this.types = types;
        this.cases = cases;
        byUid = cases.ToDictionary(c => c.UniqueID);
    }

    public static async Task<XunitV3Host> CreateAsync(string testDll, TestSelection? selection)
    {
        var testAsm = Assembly.LoadFrom(testDll);
        var filter = Filter(selection);
        var types = SelectedTypes(testAsm, selection);

        Xunit.TestContext.SetForInitialization(
            new NullSink(),
            diagnosticMessages: false,
            internalDiagnosticMessages: false);

        // Honour the suite's xunit.runner.json (ConfigReader auto-locates it beside the
        // assembly) and, on MTP, its testconfig.json (#679): suites with timing-sensitive
        // tests rely on settings like parallelizeTestCollections=false — running them with
        // Empty() options parallelizes collections and fails the baseline (seen on
        // Brighter.Core, and on Humanizer, which sets it only in testconfig.json).
        var asmConfig = new TestAssemblyConfiguration();
        XunitTestConfig.Load(asmConfig, testDll);
        var configPath = Path.Combine(Path.GetDirectoryName(testDll)!, "xunit.runner.json");

        var framework = new XunitTestFramework();
        var controller = new InProcessFrontController(
            framework,
            testAsm,
            configFilePath: File.Exists(configPath) ? configPath : null);
        var findOpts = TestFrameworkOptions.ForDiscovery(asmConfig);
        var opts = TestFrameworkOptions.ForExecution(asmConfig);

        // discover ONCE. The coverage pass discovers again (FindAndRun), but a theory row built in a static field is
        // built only here, before any mutant is active (#763). Record what this reaches under the "*" of a hit outside
        // any test, so its mutants owe a cold run, which discovers with the mutant active.
        var cases = new List<ITestCase>();
        MutantContext.Recording = true;
        try
        {
            await FindAsync(controller, findOpts, filter, types, (tc, _) =>
                {
                    // Find hands every case to this callback whatever the filter says (only FindAndRun applies it).
                    if (filter(tc))
                    {
                        lock (cases)
                        {
                            cases.Add(tc);
                        }
                    }
                    return new ValueTask<bool>(true);
                });
        }
        finally
        {
            MutantContext.Recording = false;
        }

        // attribute coverage to the current test case (xUnit v3 ambient context)
        MutantContext.CurrentTestResolver = () => Xunit.TestContext.Current?.TestCase?.UniqueID;

        return new XunitV3Host(controller, findOpts, opts, filter, types, cases, asmConfig);
    }

    /// <summary>The classes a selection keeps, for discovery to look in: only those. xUnit enumerates a theory's data
    /// while it discovers it, so discovering an excluded class would still run its data source, which can wait on
    /// what the selection left out (a database for end-to-end tests) or reach the target outside any test. Null with no
    /// selection: every class. The case filter still decides what is kept.</summary>
    internal static Type[]? SelectedTypes(Assembly testAsm, TestSelection? selection)
    {
        if (selection is null)
        {
            return null;
        }

        Type?[] all;
        try
        {
            // The types xUnit's own discovery looks in: a list of all types would also run non-public classes, which
            // the suite's own runner never does.
            all = testAsm.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            all = e.Types; // a type that can't load can't hold a test xUnit could run either
        }
        return [.. all.OfType<Type>().Where(t => t.IsVisible).Where(t => selection.Matches(t.FullName))];
    }

    /// <summary>Find over <paramref name="types"/>; nothing at all when a selection kept no class, rather than handing
    /// xUnit an empty list to interpret.</summary>
    internal static ValueTask FindAsync(InProcessFrontController controller, ITestFrameworkDiscoveryOptions findOpts,
        Func<ITestCase, bool> filter, Type[]? types, Func<ITestCase, bool, ValueTask<bool>> callback) =>
        types is { Length: 0 }
            ? ValueTask.CompletedTask
            : controller.Find(new NullSink(), findOpts, filter, new CancellationTokenSource(), types, callback);

    /// <summary>The discovery filter for a test selection: by the class xUnit says each case belongs to.</summary>
    internal static Func<ITestCase, bool> Filter(TestSelection? selection) =>
        selection is null ? _ => true : tc => selection.Matches(tc.TestClassName);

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
        if (types is { Length: 0 })
        {
            return; // the selection kept no class: the baseline sees no tests and refuses the run
        }

        await controller.FindAndRun(new XunitMessageSink(sink, config, NameOf), findOpts, opts, filter,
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
            await controller.Run(new XunitMessageSink(sink, config, NameOf), opts, run, cts);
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
    public static async Task<int> RunCold(string testDll, TestSelection? selection)
    {
        ColdOneShot.Prepare();

        var testAsm = Assembly.LoadFrom(testDll);

        Xunit.TestContext.SetForInitialization(
            new NullSink(),
            diagnosticMessages: false,
            internalDiagnosticMessages: false);

        // Same config honouring as the warm host: a suite that pins
        // parallelizeTestCollections=false must get that cold too, or the cold verdict is
        // measuring a different suite than the baseline did.
        var asmConfig = new TestAssemblyConfiguration();
        XunitTestConfig.Load(asmConfig, testDll);
        var configPath = Path.Combine(Path.GetDirectoryName(testDll)!, "xunit.runner.json");

        var framework = new XunitTestFramework();
        var controller = new InProcessFrontController(
            framework,
            testAsm,
            configFilePath: File.Exists(configPath) ? configPath : null);
        var findOpts = TestFrameworkOptions.ForDiscovery(asmConfig);
        var opts = TestFrameworkOptions.ForExecution(asmConfig);

        var cases = new List<ITestCase>();
        var filter = XunitV3Host.Filter(selection);
        await XunitV3Host.FindAsync(controller, findOpts, filter, XunitV3Host.SelectedTypes(testAsm, selection),
            (tc, _) =>
            {
                // Find hands every case to this callback whatever the filter says (only FindAndRun applies it).
                if (filter(tc))
                {
                    lock (cases)
                    {
                        cases.Add(tc);
                    }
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

        return await ColdOneShot.RunAsync(
            uid => nameOf.GetValueOrDefault(uid),
            async (sink, cts) =>
            {
                await controller.Run(new XunitMessageSink(
                    sink,
                    asmConfig,
                    uid => uid is not null && nameOf.TryGetValue(uid, out var n) ? n : uid),
                    opts, cases, cts);
                return cts.IsCancellationRequested;
            });
    }
}

/// <summary>Translates xUnit v3's message stream into the shared <see cref="RunSink"/>:
/// pass/fail counts, per-case timing, case lifecycle for the overstay watchdog, and
/// display-named failure diagnostics. Skips and other non-verdict results keep the timing
/// and heartbeat honest without touching the counts, unless the suite's failSkips or failWarn
/// settings make them failures, as its own runner does (and as the 4.x driver's sink does).</summary>
internal sealed class XunitMessageSink : IMessageSink
{
    private readonly RunSink sink;
    private readonly Func<string?, string?>? nameOf;
    private readonly bool failSkips;
    private readonly bool failWarnings;

    public XunitMessageSink(RunSink sink, TestAssemblyConfiguration config, Func<string?, string?>? nameOf = null)
    {
        this.sink = sink;
        this.nameOf = nameOf;
        failSkips = config.FailSkipsOrDefault;
        failWarnings = config.FailTestsWithWarningsOrDefault;
    }

    private string NameOf(string uid) => nameOf?.Invoke(uid) ?? uid;

    public bool OnMessage(IMessageSinkMessage message)
    {
        if (message is ITestCaseStarting tcs)
        {
            sink.CaseStarting(tcs.TestCaseUniqueID, tcs.TestCaseDisplayName, tcs.TestClassName);
        }
        else if (message is ITestCaseFinished tcf)
        {
            sink.CaseFinished(tcf.TestCaseUniqueID);
        }

        if (message is ITestPassed { Warnings.Length: > 0 } warned && failWarnings)
        {
            sink.Result(warned.TestCaseUniqueID, passed: false, (double)warned.ExecutionTime * 1000.0,
                NameOf(warned.TestCaseUniqueID) + " — a warning, with failWarn set: " + warned.Warnings![0]);
        }
        else if (message is ITestPassed p)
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
        else if (message is ITestSkipped skipped && failSkips)
        {
            sink.Result(skipped.TestCaseUniqueID, passed: false, (double)skipped.ExecutionTime * 1000.0,
                NameOf(skipped.TestCaseUniqueID) + " — skipped, with failSkips set: " + skipped.Reason);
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
