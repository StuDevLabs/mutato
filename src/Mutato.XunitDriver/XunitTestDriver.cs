using System.Reflection;
using System.Runtime.Loader;
using Mutato.HostContract;
using Xunit.Runner.Common;
using Xunit.Sdk;
using Xunit.v3;

namespace Mutato.XunitDriver;

/// <summary>
/// The test-side half of the in-process xUnit v3 4.x host (see <see cref="IMutatoXunitDriver"/>).
/// Everything xUnit-typed lives here, so the whole assembly loads into a test-rooted
/// AssemblyLoadContext where the suite's own xUnit is the only xUnit. A second copy beside mutato's
/// 3.x pin would find no tests: the suite's [Fact] would not be assignable to that copy's
/// IFactAttribute.
///
/// Where a choice can change a verdict it follows what xUnit's MTP adapter does on 4.x
/// (TestPlatformTestFramework and ProjectAssemblyRunner), because MTP is the host this one replaces.
/// </summary>
public sealed class XunitTestDriver : IMutatoXunitDriver
{
    private readonly Assembly testAsm;
    private readonly string testDll;
    private readonly TestAssemblyConfiguration config = new();
    private readonly List<ITestCase> cases = [];
    private readonly Dictionary<string, int> indexOfUid = [];
    private InProcessFrontController? controller;
    private ITestFrameworkDiscoveryOptions? findOpts;
    private ITestFrameworkExecutionOptions? runOpts;
    private Func<ITestCase, bool> filter = _ => true;
    private Type[]? types;

    public XunitTestDriver(string testDll)
    {
        this.testDll = Path.GetFullPath(testDll);
        testAsm = AssemblyLoadContext.GetLoadContext(typeof(XunitTestDriver).Assembly)!.LoadFromAssemblyPath(
            this.testDll);
        // MTP's adapter finds the test assembly this way, so a suite reading the entry assembly
        // sees the same one on either host.
        Assembly.SetEntryAssembly(testAsm);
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

        // Honour the suite's xunit.runner.json and, on MTP, its testconfig.json (#679), as the
        // 3.x host does: a suite that pins parallelizeTestCollections=false relies on it.
        XunitTestConfig.Load(config, testDll);
        // MTP's adapter turns this on unless the suite decided. It decides what a test case IS: one
        // per theory row, or one per theory. That changes the uids and the passed count the
        // orchestrator checks against them.
        config.PreEnumerateTheories ??= true;

        var configPath = Path.Combine(Path.GetDirectoryName(testDll)!, "xunit.runner.json");
        var configFile = File.Exists(configPath) ? configPath : null;
        // Not `new XunitTestFramework()`: a suite can register its own framework or a pipeline
        // startup through assembly attributes, and the suite's own runner honours both.
        var framework = RegisteredEngineConfig.GetTestFramework(testAsm, configFile);
        var startup = RegisteredEngineConfig.GetTestPipelineStartup(testAsm);
        if (startup is not null)
        {
            await startup.StartAsync(NullMessageSink.Instance);
            framework.SetTestPipelineStartup(startup);
        }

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
                // Find hands every case to this callback whatever the filter says (only FindAndRun applies it).
                if (filter(testCase))
                {
                    lock (cases)
                    {
                        cases.Add(testCase);
                        indexOfUid[testCase.UniqueID] = cases.Count - 1;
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

    public Func<string?> BuildCurrentTestResolver() => () =>
    {
        try
        {
            return Xunit.TestContext.Current?.TestCase?.UniqueID;
        }
        catch
        {
            return null;
        }
    };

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
            // In discovery order, whatever order the uids came in: MTP's adapter filters discovery
            // with a set, and it is the order the suite's own run would use.
            var selected = new List<int>(uids.Count);
            foreach (var uid in uids)
            {
                if (indexOfUid.TryGetValue(uid, out var index))
                {
                    selected.Add(index);
                }
            }
            selected.Sort();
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
    IMutatoXunitDriver driver,
    TestAssemblyConfiguration config) : IMessageSink
{
    private readonly bool failSkips = config.FailSkipsOrDefault;
    private readonly bool failWarnings = config.FailTestsWithWarningsOrDefault;
    private string? firstStartedUid;

    public bool OnMessage(IMessageSinkMessage message)
    {
        switch (message)
        {
            case ITestCaseStarting starting:
                Interlocked.CompareExchange(ref firstStartedUid, starting.TestCaseUniqueID, null);
                sink.CaseStarting(starting.TestCaseUniqueID, starting.TestCaseDisplayName, starting.TestClassName);
                break;
            case ITestCaseFinished finished:
                sink.CaseFinished(finished.TestCaseUniqueID);
                break;
            case ITestPassed passed when failWarnings && passed.Warnings is { Length: > 0 }:
                Fail(
                    passed.TestCaseUniqueID,
                    passed.ExecutionTime,
                    "a warning, with failWarn set: " + passed.Warnings[0]);
                break;
            case ITestPassed passed:
                sink.Result(passed.TestCaseUniqueID, passed: true, (double)passed.ExecutionTime * 1000.0, null);
                break;
            case ITestFailed failed:
                Fail(failed.TestCaseUniqueID, failed.ExecutionTime, Describe(failed));
                break;
            case ITestSkipped skipped when failSkips:
                Fail(skipped.TestCaseUniqueID, skipped.ExecutionTime, "skipped, with failSkips set: " + skipped.Reason);
                break;
            case ITestResultMessage other: // skipped / not-run
                sink.NonVerdict(other.TestCaseUniqueID, (double)other.ExecutionTime * 1000.0);
                break;
            case IErrorMetadata error when IsCleanupFailure(message) && firstStartedUid is { } first:
                var uid = (message as ITestCaseMessage)?.TestCaseUniqueID ?? first;
                sink.Result(uid, passed: false, millis: -1, HostFailures.CleanupPrefix + Describe(error));
                break;
        }
        return true;
    }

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
