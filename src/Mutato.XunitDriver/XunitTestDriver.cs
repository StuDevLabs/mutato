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
    private InProcessFrontController? controller;
    private ITestFrameworkDiscoveryOptions? findOpts;
    private ITestFrameworkExecutionOptions? runOpts;
    private Func<ITestCase, bool> filter = _ => true;
    private Type[]? types;

    public XunitTestDriver(string testDll)
    {
        this.testDll = Path.GetFullPath(testDll);
        // MTP's adapter finds the test assembly as the entry assembly, so a suite reading it sees the same one on
        // either host.
        testAsm = TestEntry.Load(this.testDll,
            AssemblyLoadContext.GetLoadContext(typeof(XunitTestDriver).Assembly)!.LoadFromAssemblyPath);
    }

    public int TestCount => cases.Count;

    public async Task DiscoverAsync(Func<string?, bool>? classFilter)
    {
        if (classFilter is not null)
        {
            filter = testCase => classFilter(testCase.TestClassName);
            types = SelectedTypes(testAsm, classFilter);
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
        runOpts = TestFrameworkOptions.ForExecution(config);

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
                        cases.Add(testCase);
                        indexOfUid[uid] = cases.Count - 1;
                        ShareFixture(classFixtures, testCase.TestClass?.UniqueID, uid);
                        ShareFixture(collectionFixtures, testCase.TestCollection.UniqueID, uid);
                    }
                }
                return new ValueTask<bool>(true);
            });
    }

    /// <summary>The classes the selection keeps, for discovery to look in: only those. xUnit enumerates a theory's data
    /// while it discovers it, so discovering an excluded class would still run its data source, which can wait on what
    /// the selection left out or reach the target outside any test. The case filter still decides what is kept.</summary>
    private static Type[] SelectedTypes(Assembly testAsm, Func<string?, bool> classFilter)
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
        return [.. all.OfType<Type>().Where(t => t.IsVisible).Where(t => classFilter(t.FullName))];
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

    /// <summary>With no test case running, xUnit is building or disposing a fixture at the class or collection
    /// stage, and every run of the tests sharing it does that again: such a hit is answered with the fixture's
    /// scope.</summary>
    public Func<string?> BuildCurrentTestResolver() => () =>
    {
        try
        {
            var context = Xunit.TestContext.Current;
            if (context?.TestCase?.UniqueID is { } id)
            {
                return Uid(id);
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

    // FindAndRun, not Run(cases): it executes in the runner's canonical order, as a full pass under
    // the suite's own runner does. Order-sensitive suites fail their baseline otherwise.
    public async Task RunAllAsync(IMutatoRunSink sink)
    {
        if (types is { Length: 0 })
        {
            return;
        }

        EnterContext();
        await controller!.FindAndRun(new DriverMessageSink(sink, this, config), findOpts!, runOpts!, filter,
            new CancellationTokenSource(), types);
    }

    public async Task<bool> RunTestsAsync(IReadOnlyList<string> uids, IMutatoRunSink sink, CancellationToken ct)
    {
        EnterContext();
        IReadOnlyCollection<ITestCase> run = cases;
        if (uids.Count > 0)
        {
            var selected = new List<int>(uids.Count);
            foreach (var uid in uids)
            {
                if (indexOfUid.TryGetValue(uid, out var index))
                {
                    selected.Add(index);
                }
            }
#if MUTATO_XUNIT4
            // In discovery order, whatever order the uids came in: MTP's adapter filters discovery
            // with a set, and it is the order the suite's own run would use.
            selected.Sort();
#endif
            run = selected.ConvertAll(i => cases[i]);
        }

        // Linked rather than shared because xUnit can cancel its own source on internal failures;
        // either way the verdict must read "cancelled".
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await controller!.Run(new DriverMessageSink(sink, this, config), runOpts!, run, cts);
        }
        catch (OperationCanceledException) { }
        return cts.IsCancellationRequested;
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
    TestAssemblyConfiguration config) : IMessageSink
{
    private readonly bool failSkips = config.FailSkipsOrDefault;
    private readonly bool failWarnings = config.FailTestsWithWarningsOrDefault;
    private string? firstStartedUid;
#if MUTATO_XUNIT4
    // xUnit's unique id for each method, class and collection the run started a test in → the first such test.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> firstStartedIn =
        new(StringComparer.Ordinal);
#endif

    public bool OnMessage(IMessageSinkMessage message)
    {
        switch (message)
        {
            case ITestCaseStarting starting:
                var startedUid = driver.Uid(starting.TestCaseUniqueID);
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
                sink.CaseFinished(driver.Uid(finished.TestCaseUniqueID));
                break;
            case ITestPassed passed when failWarnings && passed.Warnings is { Length: > 0 }:
                Fail(
                    driver.Uid(passed.TestCaseUniqueID),
                    passed.ExecutionTime,
                    "a warning, with failWarn set: " + passed.Warnings[0]);
                break;
            case ITestPassed passed:
                sink.Result(
                    driver.Uid(passed.TestCaseUniqueID),
                    passed: true,
                    (double)passed.ExecutionTime * 1000.0,
                    null);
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
                sink.Result(
                    ChargedTo(message, first),
                    passed: false,
                    millis: -1,
                    HostFailures.CleanupPrefix + Describe(error));
                break;
#endif
        }
        return true;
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
        var name = driver.DisplayName(uid) ?? uid;
        sink.Result(uid, passed: false, (double)executionTime * 1000.0, name + " — " + why);
    }

    private static string Describe(IErrorMetadata error) =>
        string.Join("|", error.ExceptionTypes) + ": "
        + (error.Messages.Length > 0 ? error.Messages[0]?.ReplaceLineEndings(" ¶ ") : "");
}
