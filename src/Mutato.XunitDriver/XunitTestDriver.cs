using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using Mutato.HostContract;
using Xunit.Runner.Common;
using Xunit.Sdk;
using Xunit.v3;

namespace Mutato.XunitDriver;

/// <summary>
/// The test-side half of the in-process xUnit v3 host (see <see cref="IMutatoXunitDriver"/>), built twice: against
/// 4.x as Mutato.XunitDriver (MUTATO_XUNIT4) and against the first 3.x as Mutato.Xunit3Driver. Everything xUnit-typed
/// lives here, and the agent binds it to the suite's own xUnit, the only xUnit in the suite's process.
///
/// Where a choice can change a verdict the 4.x build follows what xUnit's MTP adapter does on 4.x
/// (TestPlatformTestFramework and ProjectAssemblyRunner), because MTP is the host it replaced. The 3.x build keeps
/// what the 3.x host always did: the stock framework, no theory pre-enumeration, the cases in the order asked, and no
/// verdict from a cleanup failure.
/// </summary>
public sealed class XunitTestDriver : IMutatoXunitDriver
{
    private readonly Assembly testAsm;
    private readonly string testDll;
    private readonly TestAssemblyConfiguration config = new();
    private readonly List<ITestCase> cases = [];
    private readonly Dictionary<string, int> indexOfUid = [];
    // xUnit's unique id → the run's uid for the case (StableUids): xUnit's hashes the assembly's path, and each
    // process starts from its own copy of the tests' folder.
    private readonly Dictionary<string, string> uidOfUniqueId = new(StringComparer.Ordinal);
    private readonly StableUids stableUids = new();
    // The FixtureScope id of the fixture xUnit builds for a class or a collection, by that class's or collection's
    // unique id, and the cases that share each. Filled by discovery and read without a lock after it, as
    // uidOfUniqueId is.
    private readonly Dictionary<string, string> classFixtures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> collectionFixtures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> casesSharingFixture = new(StringComparer.Ordinal);
    // Staging metadata filled during discovery: cases sharing a class/collection fixture or an explicit
    // orderer stay together in one stage so fixture lifecycles and declared ordering are never split.
    private readonly Dictionary<int, string> atomicGroupOfIndex = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, double> observedMs =
        new(StringComparer.Ordinal);
    private bool assemblyChecked;
    private bool canStage = true;
#if MUTATO_XUNIT4
    private bool assemblyOrdersClasses;
#endif
    private bool assemblyOrdersCases;
    private InProcessFrontController? controller;
    private ITestFrameworkDiscoveryOptions? findOpts;
    private ITestFrameworkExecutionOptions? runOpts;
    private ITestFrameworkExecutionOptions? failFastRunOpts;
    private Func<ITestCase, bool> filter = _ => true;
    private Type[]? types;
    private Action<string?>? publishSingleTest;

    public XunitTestDriver(string testDll)
    {
        this.testDll = Path.GetFullPath(testDll);
        // MTP's adapter finds the test assembly as the entry assembly, so a suite reading it sees the same one on
        // either host.
        testAsm = TestEntry.Load(this.testDll,
            AssemblyLoadContext.GetLoadContext(typeof(XunitTestDriver).Assembly)!.LoadFromAssemblyPath);
    }

    public int TestCount => cases.Count;

    public async Task DiscoverAsync(TestFilter? selection)
    {
        if (selection is not null)
        {
            filter = testCase => selection.Keeps(testCase.TestClassName, testCase.TestMethodName,
                TestFilter.Traits(testCase.Traits));
            if (selection.ByClass)
            {
                types = SelectedTypes(testAsm, selection);
            }
        }

        EnterContext();

        // Honour the suite's xunit.runner.json and, on MTP, its testconfig.json, as the
        // 3.x host does: a suite that pins parallelizeTestCollections=false relies on it.
        XunitTestConfig.Load(config, testDll);
        var configPath = Path.Combine(Path.GetDirectoryName(testDll)!, "xunit.runner.json");
        var configFile = File.Exists(configPath) ? configPath : null;
#if MUTATO_XUNIT4
        // MTP's adapter turns this on unless the suite decided. It decides what a test case IS: one
        // per theory row, or one per theory. That changes the uids and the passed count the
        // orchestrator checks against them.
        config.PreEnumerateTheories ??= true;

        // Not `new XunitTestFramework()`: a suite can register its own framework or a pipeline
        // startup through assembly attributes, and the suite's own runner honours both.
        var framework = RegisteredEngineConfig.GetTestFramework(testAsm, configFile);
        var startup = RegisteredEngineConfig.GetTestPipelineStartup(testAsm);
        if (startup is not null)
        {
            await startup.StartAsync(NullMessageSink.Instance);
            framework.SetTestPipelineStartup(startup);
        }
#else
        var framework = new XunitTestFramework();
#endif

        controller = new InProcessFrontController(framework, testAsm, configFile);
        findOpts = TestFrameworkOptions.ForDiscovery(config);
        config.SynchronousMessageReporting = true;
        runOpts = TestFrameworkOptions.ForExecution(config);

        var fastConfig = new TestAssemblyConfiguration();
        XunitTestConfig.Load(fastConfig, testDll);
        // StopOnFail + SynchronousMessageReporting stop xUnit scheduling the next test in a
        // collection before the failure message reaches the sink and cancels the token.
        fastConfig.StopOnFail = true;
        fastConfig.SynchronousMessageReporting = true;
        failFastRunOpts = TestFrameworkOptions.ForExecution(fastConfig);

        if (types is { Length: 0 })
        {
            return; // the selection kept no class: the baseline sees no tests and refuses the run
        }

        await controller.Find(NullMessageSink.Instance, findOpts, filter, new CancellationTokenSource(), types,
            (testCase, _) =>
            {
                // Find hands every case to this callback whatever the filter says (only FindAndRun applies it), so
                // every case gets its uid, and a uid is the same whichever selection a process runs.
                lock (cases)
                {
                    var uid = uidOfUniqueId[testCase.UniqueID] = stableUids.Next(KeyOf(testCase));
                    if (filter(testCase))
                    {
                        var idx = cases.Count;
                        cases.Add(testCase);
                        indexOfUid[uid] = idx;
                        ShareFixture(classFixtures, testCase.TestClass?.UniqueID, uid);
                        ShareFixture(collectionFixtures, testCase.TestCollection.UniqueID, uid);
                        RecordStagingMetadata(testCase, idx);
                    }
                }
                return new ValueTask<bool>(true);
            });
    }

    /// <summary>The classes the selection keeps, for discovery to look in: only those. xUnit enumerates a theory's data
    /// while it discovers it, so discovering an excluded class would still run its data source, which can wait on what
    /// the selection left out or reach the target outside any test. The case filter still decides what is kept.</summary>
    private static Type[] SelectedTypes(Assembly testAsm, TestFilter selection)
    {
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
        return [.. all.OfType<Type>().Where(t => t.IsVisible).Where(t => selection.KeepsClass(t.FullName))];
    }

    /// <summary>The run's uid for the case xUnit calls <paramref name="uniqueId"/>, by its name alone when discovery
    /// didn't list it. Read without a lock: discovery has filled the map before any test runs, and nothing writes it after.</summary>
    internal string Uid(string uniqueId) =>
        uidOfUniqueId.TryGetValue(uniqueId, out var uid) ? uid : StableUids.Of(uniqueId);

    private static string KeyOf(ITestCase testCase) =>
        $"{testCase.TestClassName}\n{testCase.TestMethodName}\n{testCase.TestCaseDisplayName}";

    private void ShareFixture(Dictionary<string, string> fixtures, string? ownerId, string uid)
    {
        if (ownerId is null)
        {
            return;
        }

        if (!fixtures.TryGetValue(ownerId, out var scope))
        {
            fixtures[ownerId] = scope =
                FixtureScope.Prefix + casesSharingFixture.Count.ToString(CultureInfo.InvariantCulture);
            casesSharingFixture[scope] = [];
        }
        casesSharingFixture[scope].Add(uid);
    }

    [ThreadStatic]
    private static XunitTestDriver? tCachedDriver;
    [ThreadStatic]
    private static ITestCase? tCachedCase;
    [ThreadStatic]
    private static string? tCachedUid;

    /// <summary>With no test case running, xUnit is building or disposing a fixture at the class or collection
    /// stage, and every run of the tests sharing it does that again: such a hit is answered with the fixture's
    /// scope.</summary>
    public Func<string?> BuildCurrentTestResolver() => () =>
    {
        try
        {
            var context = Xunit.TestContext.Current;
            if (context?.TestCase is { } tc)
            {
                if (ReferenceEquals(tc, tCachedCase) && ReferenceEquals(this, tCachedDriver))
                {
                    return tCachedUid;
                }

                var uid = Uid(tc.UniqueID);
                tCachedDriver = this;
                tCachedCase = tc;
                tCachedUid = uid;
                return uid;
            }

            return context?.PipelineStage switch
            {
                Xunit.TestPipelineStage.TestClassExecution => ScopeOf(classFixtures, context.TestClass?.UniqueID),
                Xunit.TestPipelineStage.TestCollectionExecution =>
                    ScopeOf(collectionFixtures, context.TestCollection?.UniqueID),
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    };

    private static string? ScopeOf(Dictionary<string, string> fixtures, string? ownerId) =>
        ownerId is not null && fixtures.TryGetValue(ownerId, out var scope) ? scope : null;

    public IReadOnlyList<string>? TestsSharingFixture(string scope) =>
        casesSharingFixture.TryGetValue(scope, out var uids) ? uids : null;

    public string? DisplayName(string uid) =>
        indexOfUid.TryGetValue(uid, out var index) ? cases[index].TestCaseDisplayName : null;

    private void RecordStagingMetadata(ITestCase testCase, int idx)
    {
        if (!assemblyChecked)
        {
            assemblyChecked = true;
            var asm = testCase.TestCollection.TestAssembly;
            if (asm is IXunitTestAssembly xAsm && xAsm.AssemblyFixtureTypes.Count > 0)
            {
                // Each controller.Run builds and disposes assembly fixtures; avoid repeating that work.
                canStage = false;
            }
#if MUTATO_XUNIT4
            if (asm is ICoreTestAssembly cAsm)
            {
                if (cAsm.TestCollectionOrderer is not null)
                {
                    canStage = false;
                }

                assemblyOrdersClasses = cAsm.TestClassOrderer is not null;
                assemblyOrdersCases = cAsm.TestCaseOrderer is not null || cAsm.TestMethodOrderer is not null;
            }
#else
            if (asm is IXunitTestAssembly oAsm)
            {
                if (oAsm.TestCollectionOrderer is not null)
                {
                    canStage = false;
                }

                assemblyOrdersCases = oAsm.TestCaseOrderer is not null;
            }
#endif
        }

        if (GroupKeyOf(testCase) is { } groupKey)
        {
            atomicGroupOfIndex[idx] = groupKey;
        }
    }

    private string? GroupKeyOf(ITestCase testCase)
    {
        var col = testCase.TestCollection;
        var colGrouped = col is IXunitTestCollection xCol
            && (xCol.CollectionFixtureTypes.Count > 0 || xCol.ClassFixtureTypes.Count > 0);
#if MUTATO_XUNIT4
        colGrouped |= assemblyOrdersClasses
            || (col is ICoreTestCollection cCol
                && (cCol.TestCaseOrderer is not null
                    || cCol.TestClassOrderer is not null
                    || cCol.TestMethodOrderer is not null));
#else
        colGrouped |= col is IXunitTestCollection oCol && oCol.TestCaseOrderer is not null;
#endif
        if (colGrouped)
        {
            return "col:" + col.UniqueID;
        }

        if (testCase.TestClass is { } cls)
        {
            var clsGrouped = assemblyOrdersCases
                || (cls is IXunitTestClass xCls && xCls.ClassFixtureTypes.Count > 0);
#if MUTATO_XUNIT4
            clsGrouped |= cls is ICoreTestClass cCls
                && (cCls.TestCaseOrderer is not null || cCls.TestMethodOrderer is not null);
#else
            clsGrouped |= cls is IXunitTestClass oCls && oCls.TestCaseOrderer is not null;
#endif
            if (clsGrouped)
            {
                return "cls:" + cls.UniqueID;
            }
        }

#if MUTATO_XUNIT4
        if (testCase.TestMethod is ICoreTestMethod cMethod && cMethod.TestCaseOrderer is not null)
        {
            return "mth:" + testCase.TestMethod.UniqueID;
        }
#endif
        return null;
    }

    internal void RecordObservedDuration(string uid, double millis)
    {
        if (millis >= 0)
        {
            observedMs[uid] = millis;
        }
    }

    public void PublishSingleTest(Action<string?> publish) => publishSingleTest = publish;

    // FindAndRun, not Run(cases): it executes in the runner's canonical order, as a full pass under
    // the suite's own runner does. Order-sensitive suites fail their baseline otherwise.
    public async Task RunAllAsync(IMutatoRunSink sink)
    {
        if (types is { Length: 0 })
        {
            return;
        }

        EnterContext();
        try
        {
            await controller!.FindAndRun(
                new DriverMessageSink(sink, this, config, publishSingleTest: publishSingleTest),
                findOpts!, runOpts!, filter, new CancellationTokenSource(), types);
        }
        finally
        {
            publishSingleTest?.Invoke(null);
        }
    }

    public async Task<bool> RunTestsAsync(IReadOnlyList<string> uids, IMutatoRunSink sink, CancellationToken ct,
        bool failFast = false, IReadOnlyDictionary<string, int>? caseBudgets = null)
    {
        EnterContext();
        var execOpts = failFast ? failFastRunOpts! : runOpts!;

        // Linked rather than shared because xUnit can cancel its own source on internal failures;
        // either way the verdict must read "cancelled".
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        if (uids.Count == 0)
        {
            await RunOneBatchAsync(cases, sink, execOpts, failFast, cts);
            return cts.IsCancellationRequested;
        }

        var selected = new List<(int Index, string Uid)>(uids.Count);
        var seen = new HashSet<int>();
        foreach (var uid in uids)
        {
            if (indexOfUid.TryGetValue(uid, out var index) && seen.Add(index))
            {
                selected.Add((index, uid));
            }
        }

        if (selected.Count == 0)
        {
            return cts.IsCancellationRequested;
        }

        if (!failFast || !canStage || selected.Count == 1)
        {
            var indices = selected.ConvertAll(s => s.Index);
#if MUTATO_XUNIT4
            // In discovery order, whatever order the uids came in: MTP's adapter filters discovery
            // with a set, and it is the order the suite's own run would use.
            indices.Sort();
#endif
            await RunOneBatchAsync(indices.ConvertAll(i => cases[i]), sink, execOpts, failFast, cts);
            return cts.IsCancellationRequested;
        }

        // xUnit runs collections in parallel in random order and orders cases within a class by hash,
        // so passing every covering test in one controller.Run discards the caller's known-killer-first
        // and fastest-first priority order and starts slow tests alongside 1ms tests. Execute in
        // geometrically growing stages in priority order, keeping fixture-sharing and explicitly-ordered
        // groups intact and sorting within each stage into canonical discovery order.
        var stages = TestStagePlanner.Plan(selected, i => atomicGroupOfIndex.GetValueOrDefault(i),
            u => EstimateMs(u, caseBudgets));
        foreach (var stage in stages)
        {
            if (cts.IsCancellationRequested)
            {
                break;
            }
#if MUTATO_XUNIT4
            stage.Sort();
#endif
            var batch = stage.ConvertAll(i => cases[i]);
            if (await RunOneBatchAsync(batch, sink, execOpts, failFast, cts))
            {
                break;
            }
        }

        return cts.IsCancellationRequested;
    }

    private async Task<bool> RunOneBatchAsync(IReadOnlyCollection<ITestCase> batch, IMutatoRunSink sink,
        ITestFrameworkExecutionOptions execOpts, bool failFast, CancellationTokenSource cts)
    {
        var msgSink = new DriverMessageSink(sink, this, config, failFast, cts);
        try
        {
            await controller!.Run(msgSink, execOpts, batch, cts);
        }
        catch (OperationCanceledException) { }
        return msgSink.SawFailure;
    }

    // Estimates a test's unmutated cost for stage sizing: observed duration in this worker first,
    // otherwise inferred from the orchestrator's per-test budget (clamped at 1000ms for <=125ms tests,
    // and 4 * baseline + 500 above that).
    private double EstimateMs(string uid, IReadOnlyDictionary<string, int>? caseBudgets)
    {
        if (observedMs.TryGetValue(uid, out var ms))
        {
            return Math.Max(ms, 0.5);
        }

        if (caseBudgets is not null && caseBudgets.TryGetValue(uid, out var budget) && budget > 1000)
        {
            return Math.Max(125.0, (budget - 500) / 4.0);
        }

        return 1.0;
    }

    /// <summary>TestContext is an AsyncLocal, so an earlier entry's setup died with its async flow.
    /// Each entry point sets it up again, or the runner throws "Cannot get KeyValueStorage on the
    /// idle test context".</summary>
    private static void EnterContext() =>
        Xunit.TestContext.SetForInitialization(NullMessageSink.Instance, diagnosticMessages: false,
            internalDiagnosticMessages: false);
}

/// <summary>Translates xUnit's message stream into the corlib-only sink. Beyond passes and failures it
/// follows the two things the suite's own runner counts as failures: a cleanup failure (MTP's adapter
/// reports it as an error on the tests in that scope, so a mutant that only breaks a Dispose dies),
/// and the suite's failSkips and failWarn settings.</summary>
internal sealed class DriverMessageSink(
    IMutatoRunSink sink,
    XunitTestDriver driver,
    TestAssemblyConfiguration config,
    bool failFast = false,
    CancellationTokenSource? cts = null,
    Action<string?>? publishSingleTest = null) : IMessageSink
{
    private readonly bool failSkips = config.FailSkipsOrDefault;
    private readonly bool failWarnings = config.FailTestsWithWarningsOrDefault;
    private string? firstStartedUid;
    private int sawFailure;
    private readonly object singleLock = new();
    private readonly List<string> casesActive = [];
    private int collectionsActive;
    private bool singlePublished;

    private void CollectionsChanged(int delta)
    {
        lock (singleLock)
        {
            collectionsActive += delta;
            PublishSingle(caseChanged: false);
        }
    }

    private void CaseStarted(string uid)
    {
        lock (singleLock)
        {
            casesActive.Add(uid);
            PublishSingle(caseChanged: true);
        }
    }

    private void CaseFinished(string uid)
    {
        lock (singleLock)
        {
            casesActive.Remove(uid);
            PublishSingle(caseChanged: true);
        }
    }

    // Caller holds singleLock.
    private void PublishSingle(bool caseChanged)
    {
        var single = collectionsActive == 1 && casesActive.Count == 1;
        if (single || singlePublished || caseChanged)
        {
            singlePublished = single;
            publishSingleTest?.Invoke(single ? casesActive[0] : null);
        }
    }
#if MUTATO_XUNIT4
    // xUnit's unique id for each method, class and collection the run started a test in → the first such test.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> firstStartedIn =
        new(StringComparer.Ordinal);
#endif

    public bool SawFailure => Volatile.Read(ref sawFailure) != 0;

    public bool OnMessage(IMessageSinkMessage message)
    {
        switch (message)
        {
            case ITestCollectionStarting:
                CollectionsChanged(1);
                break;
            case ITestCollectionFinished:
                CollectionsChanged(-1);
                break;
            case ITestCaseStarting starting:
                var startedUid = driver.Uid(starting.TestCaseUniqueID);
                CaseStarted(startedUid);
                Interlocked.CompareExchange(ref firstStartedUid, startedUid, null);
#if MUTATO_XUNIT4
                foreach (var owner in (string?[])
                    [starting.TestMethodUniqueID, starting.TestClassUniqueID, starting.TestCollectionUniqueID])
                {
                    if (owner is not null)
                    {
                        firstStartedIn.TryAdd(owner, startedUid);
                    }
                }
#endif
                sink.CaseStarting(startedUid, starting.TestCaseDisplayName, starting.TestClassName);
                break;
            case ITestCaseFinished finished:
                var finishedUid = driver.Uid(finished.TestCaseUniqueID);
                CaseFinished(finishedUid);
                sink.CaseFinished(finishedUid);
                break;
            case ITestPassed passed when failWarnings && passed.Warnings is { Length: > 0 }:
                Fail(
                    driver.Uid(passed.TestCaseUniqueID),
                    passed.ExecutionTime,
                    "a warning, with failWarn set: " + passed.Warnings[0]);
                break;
            case ITestPassed passed:
                var passedUid = driver.Uid(passed.TestCaseUniqueID);
                var passedMs = (double)passed.ExecutionTime * 1000.0;
                driver.RecordObservedDuration(passedUid, passedMs);
                sink.Result(passedUid, passed: true, passedMs, null);
                break;
            case ITestFailed failed:
                Fail(driver.Uid(failed.TestCaseUniqueID), failed.ExecutionTime, Describe(failed));
                break;
            case ITestSkipped skipped when failSkips:
                Fail(
                    driver.Uid(skipped.TestCaseUniqueID),
                    skipped.ExecutionTime,
                    "skipped, with failSkips set: " + skipped.Reason);
                break;
            case ITestResultMessage other: // skipped / not-run
                sink.NonVerdict(driver.Uid(other.TestCaseUniqueID), (double)other.ExecutionTime * 1000.0);
                break;
#if MUTATO_XUNIT4
            case IErrorMetadata error when IsCleanupFailure(message) && firstStartedUid is { } first:
                Volatile.Write(ref sawFailure, 1);
                sink.Result(
                    ChargedTo(message, first),
                    passed: false,
                    millis: -1,
                    HostFailures.CleanupPrefix + Describe(error));
                break;
#endif
        }

        return !(failFast && (SawFailure || cts?.IsCancellationRequested == true));
    }

#if MUTATO_XUNIT4
    /// <summary>The test a cleanup failure is charged to. One that names no test goes to the first test the run
    /// started in the method, class or collection whose cleanup failed: run alone, that test builds and disposes what
    /// failed, so the clean replay reads the failure on its own path. The assembly's cleanup, which every run repeats,
    /// goes to the run's first test.</summary>
    private string ChargedTo(IMessageSinkMessage message, string first) => message switch
    {
        ITestCaseMessage test => driver.Uid(test.TestCaseUniqueID),
        ITestMethodMessage { TestMethodUniqueID: { } id } when firstStartedIn.TryGetValue(id, out var uid) => uid,
        ITestClassMessage { TestClassUniqueID: { } id } when firstStartedIn.TryGetValue(id, out var uid) => uid,
        ITestCollectionMessage collection
            when firstStartedIn.TryGetValue(collection.TestCollectionUniqueID, out var uid) => uid,
        _ => first,
    };
#endif

    private static bool IsCleanupFailure(IMessageSinkMessage message) =>
        message is ITestAssemblyCleanupFailure or ITestCollectionCleanupFailure or ITestClassCleanupFailure
            or ITestMethodCleanupFailure or ITestCaseCleanupFailure or ITestCleanupFailure;

    private void Fail(string uid, decimal executionTime, string why)
    {
        Volatile.Write(ref sawFailure, 1);
        var name = driver.DisplayName(uid) ?? uid;
        sink.Result(uid, passed: false, (double)executionTime * 1000.0, name + " — " + why);
    }

    private static string Describe(IErrorMetadata error) =>
        string.Join("|", error.ExceptionTypes) + ": "
        + (error.Messages.Length > 0 ? error.Messages[0]?.ReplaceLineEndings(" ¶ ") : "");
}
