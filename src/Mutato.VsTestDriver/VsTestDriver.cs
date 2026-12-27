using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;
using Mutato;
using Mutato.HostContract;

namespace Mutato.VsTestDriver;

/// <summary>
/// The in-process VSTest host's test side (see <see cref="IMutatoVsTestDriver"/>): the last-resort host for suites only
/// a VSTest adapter can run (xUnit v2, classic MSTest, NUnit before 3.14, Expecto). It skips vstest.console and
/// testhost: the adapter beside the tests (*TestAdapter.dll) implements ITestDiscoverer / ITestExecutor from the stable
/// ObjectModel ABI, so it is loaded in the suite's own process and driven directly against stub run contexts. Tests
/// then run in this process, which mutant activation and coverage recording require.
/// <para>
/// Discovery happens once; each run passes the cached TestCase subset (adapters carry their own state in TestCase
/// properties, so nothing re-discovers). The runsettings force serial
/// execution, and the sink's CaseStarting/CaseFinished bracket each case, which is how the host knows the current test.
/// The adapter ABI is synchronous, so a run happens on the calling thread.
/// </para>
/// <para>
/// The adapters, the suite and its whole closure are the suite's own copies in the default context: the process is
/// the suite's, and what its deps.json leaves out is probed beside the tests, as testhost does.
/// </para>
/// </summary>
public sealed class VsTestDriver : IMutatoVsTestDriver
{
    private readonly string testDll;
    private AdapterSet? adapters;
    private List<TestCase> cases = [];
    private Dictionary<string, TestCase> byUid = new(StringComparer.Ordinal);
    private Dictionary<Guid, string> uidOfId = [];
    private Func<string, string?> classOfName = _ => null;

    public VsTestDriver(string testDll)
    {
        this.testDll = Path.GetFullPath(testDll);
        Stderr = Console.Error;
    }

    /// <summary>The process's own stderr, held from before any test runs: the adapters' messages go here, never to
    /// whatever Console.Error is when one arrives. NUnit swaps Console.Error for its capturing writer while a test
    /// runs, and its adapter forwards what that writer captures as a Warning message: echoed back into the capture,
    /// it would go round again until the stack overflowed.</summary>
    internal TextWriter Stderr
    {
        get;
    }

    public string AdapterNames => adapters?.Names ?? "";

    public int TestCount => cases.Count;

    /// <summary>The uid of a case discovery found (<see cref="UidsOf"/>), or of one an adapter reports that it
    /// didn't: the same hash without an ordinal.</summary>
    internal string Uid(TestCase tc) => uidOfId.TryGetValue(tc.Id, out var uid) ? uid : StableUids.Of(KeyOf(tc));

    /// <summary>
    /// The uid of each case discovery found, by its <see cref="TestCase.Id"/> (<see cref="StableUids"/>): keyed by its
    /// executor, fully qualified name and display name. Not the adapter's TestCase.Id itself, which hashes the
    /// source's full path too.
    /// </summary>
    public static Dictionary<Guid, string> UidsOf(IEnumerable<TestCase> found)
    {
        var stable = new StableUids();
        var uids = new Dictionary<Guid, string>();
        foreach (var tc in found)
        {
            uids[tc.Id] = stable.Next(KeyOf(tc));
        }
        return uids;
    }

    static string KeyOf(TestCase tc) => $"{tc.ExecutorUri}\n{tc.FullyQualifiedName}\n{tc.DisplayName}";

    // Parallelism off in both dialects the adapters understand: RunConfiguration's generic
    // switch (the xUnit v2 and MSTest adapters honour it) and NUnit's own worker knob
    // (0 = run inline on the engine thread). DisableAppDomain is a no-op on modern .NET but
    // keeps a net-framework-shaped adapter from trying.
    // Serial is not enough for NUnit: it runs test bodies on its own thread and reports
    // start/end through an asynchronous event pump, so RecordStart lags the code actually
    // running and coverage is credited to whichever test last STARTED — a mutant reached by one
    // test then reruns another and scores a false Survived. CollectDataForEachTestSeparately is
    // the standard VSTest switch for per-test data collection (Live Unit Testing sets it); the
    // NUnit adapter (3.15+) answers it with synchronous events, which is exactly that contract.
    // Adapters before 3.15 (3.9-3.14) don't know that switch: they turn synchronous events on only when the
    // settings list an in-process data collector, Live Unit Testing's original contract. Mutato is one (it
    // collects each test's coverage in the test process), so it names itself there. Without it an old adapter
    // credits a test's hits to the test before it. Nothing loads
    // the collector: that is testhost's job, and this host is the platform. The xUnit and MSTest adapters don't
    // read the section.
    // AssemblySelectLimit: NUnit3TestAdapter runs the WHOLE assembly when it is handed more than
    // 2,000 cases (its default), dropping the selection: a large warm rerun would run every test,
    // and --exclude-test-class would exclude nothing from a cold full-suite run.
    // TargetFrameworkVersion: vstest always writes it, and old adapters (xunit.runner.visualstudio 2.3) read it with
    // no null check.
    public static readonly string SettingsXml = $"""
        <RunSettings>
          <RunConfiguration>
            <TargetFrameworkVersion>.NETCoreApp,Version=v{Environment.Version.Major}.{Environment.Version.Minor}</TargetFrameworkVersion>
            <DisableAppDomain>true</DisableAppDomain>
            <DisableParallelization>true</DisableParallelization>
            <CollectDataForEachTestSeparately>true</CollectDataForEachTestSeparately>
          </RunConfiguration>
          <InProcDataCollectionRunSettings>
            <InProcDataCollectors>
              <InProcDataCollector uri="InProcDataCollector://Mutato/Coverage/1.0" friendlyName="mutato coverage" />
            </InProcDataCollectors>
          </InProcDataCollectionRunSettings>
          <NUnit>
            <NumberOfTestWorkers>0</NumberOfTestWorkers>
            <AssemblySelectLimit>2147483647</AssemblySelectLimit>
          </NUnit>
        </RunSettings>
        """;

    /// <summary>How long a run waits, after RunTests returns, for its own Cancel() to finish.</summary>
    internal const int CancelSettleMs = 5000;

    public void Discover(IReadOnlyList<string> adapterFiles, TestFilter? filter,
        Func<string, string?> classOfQualifiedName, Func<string, string> methodOfQualifiedName)
    {
        classOfName = classOfQualifiedName;
        ProbeTestDir(Path.GetDirectoryName(testDll)!);
        NUnit3TraceLatch.Track();
        adapters = AdapterSet.Load(adapterFiles);
        var sink = new CaseSink();
        var ctx = new StubDiscoveryContext(SettingsXml);
        var logger = new StderrLogger(Stderr);
        NUnit3TraceLatch.Reset();
        foreach (var d in adapters.Discoverers)
        {
            d.DiscoverTests(new[] { testDll }, ctx, logger, sink);
        }

        IEnumerable<TestCase> found = sink.Cases.DistinctBy(c => c.Id).ToList();
        // Over every case found, before any filter: a uid is the same whichever selection a process runs.
        uidOfId = UidsOf(found);
        if (filter is not null)
        {
            found = found.Where(c => filter.Keeps(ClassOf(c), MethodOf(c, methodOfQualifiedName), TraitsOf(c)));
        }

        cases = found.ToList();
        byUid = cases.ToDictionary(Uid, StringComparer.Ordinal);
    }

    /// <summary>
    /// What testhost does for a VSTest run: answer a name nothing else bound with the file of that name beside the tests.
    /// Adapter packages copy their own dependencies there without a deps.json entry (NUnit3TestAdapter's
    /// nunit.engine.api, xunit.runner.visualstudio's runner utilities), so the suite's trusted assemblies don't name
    /// them. Only names the default context failed to bind reach this, so it never replaces a suite's own copy.
    /// </summary>
    private static void ProbeTestDir(string testDir)
    {
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var path = name.Name is null ? null : Path.Combine(testDir, name.Name + ".dll");
            if (path is null || !File.Exists(path))
            {
                return null;
            }

            // A native or corrupt file, or one whose identity clashes with a loaded one, stays unresolved: throwing out
            // of a Resolving handler would fail the original load with this exception instead.
            try
            {
                return context.LoadFromAssemblyPath(path);
            }
            catch
            {
                return null;
            }
        };
    }

    /// <summary>The class a case belongs to: the <c>ManagedType</c> its adapter sets (NUnit and MSTest do), or else
    /// whatever its fully qualified name says, which a custom test name with a dot in it can mislead.</summary>
    internal string? ClassOf(TestCase c) => ClassOf(c, classOfName);

    /// <inheritdoc cref="ClassOf(TestCase)"/>
    public static string? ClassOf(TestCase c, Func<string, string?> classOfQualifiedName) =>
        c.Properties.FirstOrDefault(p => p.Id == "TestCase.ManagedType") is { } managed
        && c.GetPropertyValue(managed) is string { Length: > 0 } type
            ? type
            : classOfQualifiedName(c.FullyQualifiedName);

    /// <summary>The method a case runs: the <c>ManagedMethod</c> its adapter sets, less its parameters
    /// (<c>Adds(System.Int32)</c>) and the quotes round a name C# couldn't spell, or else whatever its fully qualified
    /// name says.</summary>
    public static string MethodOf(TestCase c, Func<string, string> methodOfQualifiedName)
    {
        if (c.Properties.FirstOrDefault(p => p.Id == "TestCase.ManagedMethod") is not { } managed
            || c.GetPropertyValue(managed) is not string { Length: > 0 } method)
        {
            return methodOfQualifiedName(c.FullyQualifiedName);
        }

        if (method[0] != '\'')
        {
            var end = method.AsSpan().IndexOfAny('(', '`');
            return end < 0 ? method : method[..end];
        }

        var name = new StringBuilder(method.Length);
        for (var i = 1; i < method.Length && method[i] != '\''; i++)
        {
            name.Append(method[i] == '\\' && i + 1 < method.Length ? method[++i] : method[i]);
        }

        return name.ToString();
    }

    /// <summary>A case's traits, and the categories MSTest's and NUnit's adapters keep in a property of their own.</summary>
    public static IEnumerable<KeyValuePair<string, string>> TraitsOf(TestCase c) =>
        c.Traits.Select(t => KeyValuePair.Create(t.Name, t.Value)).Concat(
            c.Properties.Where(p => p.Id is "MSTestDiscoverer.TestCategory" or "NUnit.TestCategory")
                .SelectMany(p => c.GetPropertyValue(p) as string[] ?? [])
                .Select(v => KeyValuePair.Create(TestFilter.Category, v)));

    public string? DisplayName(string uid) => byUid.TryGetValue(uid, out var c) ? c.DisplayName : null;

    public void Run(IReadOnlyList<string>? uids, IMutatoRunSink sink, bool quiet, CancellationToken ct)
    {
        IReadOnlyList<TestCase> run = cases;
        if (uids is not null)
        {
            var selected = new List<TestCase>(uids.Count);
            foreach (var u in uids)
            {
                if (byUid.TryGetValue(u, out var c))
                {
                    selected.Add(c);
                }
            }
            run = selected;
        }

        // ITestExecutor has no fail-fast option, but it HAS Cancel(): the host's token (total budget, first-failure
        // bail, overstay watchdog) is wired to it. The handle records the failure before the bail cancels, so (unlike
        // TUnit --fail-fast) the teardown can't drop the verdict.
        ExecutorRun? currentExec = null;
        Task? cancelling = null;

        void CancelRun()
        {
            // Cancel() runs OFF the thread that fired the token, as vstest.console calls it. The first-failure bail
            // fires inside RecordResult, on the adapter's own test thread, and NUnit's Cancel() blocks until the run
            // it stops has wound down: StopRun waits, up to 5 s, for the engine's WorkItemTracker to see every started
            // test finish. Inline, that wait would hold the one thread that would finish them, so each kill would
            // stall 5 s and RunTests might never return. MSTest's stop flag is the exception: it is flipped here,
            // before RecordResult returns, because a queued Cancel() races the adapter's next test.
            var exec = Volatile.Read(ref currentExec);
            if (exec is not null)
            {
                var stopping = exec.RequestStop();
                Volatile.Write(
                    ref cancelling,
                    Task.WhenAll(
                        stopping,
                        Task.Run(() =>
                        {
                            try
                            {
                                exec.Cancel();
                            }
                            catch { }
                        })));
            }
        }

        // Disposed before the wait below: a callback already running finishes, and none starts.
        using (ct.Register(CancelRun))
        {
            try
            {
                RunCases(run, new RunHandle(sink, this, quiet), ex => Volatile.Write(ref currentExec, ex), ct);
            }
            catch (OperationCanceledException) { }
        }
        // The next run must not meet this one's cancel. NUnit's returns as the run it stopped ends; the bound only
        // keeps an adapter whose Cancel() hangs from stalling the lane.
        Volatile.Read(ref cancelling)?.Wait(CancelSettleMs);
    }

    /// <summary>Run <paramref name="run"/> through the owning executor(s): a FRESH instance per call, because Cancel()
    /// latches on some adapters. RunTests blocks until the group completes; unexpected executor exceptions propagate
    /// (the worker dies, the orchestrator respawns and scores the mutant Killed). Once <paramref name="ct"/> is
    /// cancelled no further group starts: the token's own callback cancels the executor already running (MSTest 4's
    /// then throws OperationCanceledException out of RunTests, which the caller expects).</summary>
    private void RunCases(IReadOnlyList<TestCase> run, RunHandle handle, Action<ExecutorRun> onExecutor,
        CancellationToken ct)
    {
        var ctx = new StubRunContext(SettingsXml);
        NUnit3TraceLatch.Reset();
        foreach (var group in run.GroupBy(adapters!.ExecutorTypeFor))
        {
            using var exec = ExecutorRun.Create(group.Key);
            onExecutor(exec);
            if (ct.IsCancellationRequested)
            {
                return;
            }
            exec.Executor.RunTests(group.ToList(), ctx, handle);
        }
    }
}

/// <summary>
/// One executor for one RunTests call, and how to stop it. <see cref="Cancel"/> is
/// <see cref="ITestExecutor.Cancel"/>, except for MSTest 4.x, which ignores it on the VSTest path: Cancel() sets
/// the run's own token, but the check before each test reads the token the executor was CONSTRUCTED with, and the
/// public constructor passes <see cref="CancellationToken.None"/>. A cancelled MSTest 4 run therefore went on through
/// every remaining test (a kill of a mutant covered by 33 tests failed all 33, each on the poisoned deadline), and
/// only async tests that watch <c>TestContext.CancellationToken</c> noticed. MSTest's own MTP bridge builds the
/// executor through its internal <c>MSTestExecutor(CancellationToken, ...)</c> constructor; this does the same with
/// a token it cancels alongside Cancel(). MSTest 3.x has the constructor too and honours either.
/// </summary>
internal sealed class ExecutorRun : IDisposable
{
    private const string MSTestExecutorType = "Microsoft.VisualStudio.TestPlatform.MSTest.TestAdapter.MSTestExecutor";

    private readonly CancellationTokenSource? stop;

    private ExecutorRun(ITestExecutor executor, CancellationTokenSource? stop)
    {
        Executor = executor;
        this.stop = stop;
    }

    public ITestExecutor Executor
    {
        get;
    }

    public static ExecutorRun Create(Type executorType)
    {
        if (executorType.FullName == MSTestExecutorType && TokenConstructor(executorType) is { } ctor)
        {
            var stop = new CancellationTokenSource();
            try
            {
                var args = ctor
                    .GetParameters()
                    .Select((p, i) => i == 0 ? (object)stop.Token : p.DefaultValue)
                    .ToArray();
                return new ExecutorRun((ITestExecutor)ctor.Invoke(args), stop);
            }
            catch (Exception e) when (e is TargetInvocationException or ArgumentException or MemberAccessException)
            {
                // A constructor of this shape that won't take our token: the public one still runs the tests, and
                // only the bail is lost.
                stop.Dispose();
            }
        }

        return new ExecutorRun((ITestExecutor)Activator.CreateInstance(executorType)!, null);
    }

    /// <summary>The non-public constructor whose first parameter is a <see cref="CancellationToken"/> and whose
    /// others (4.x's telemetry sender) are optional, or null.</summary>
    internal static ConstructorInfo? TokenConstructor(Type executorType) =>
        executorType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).FirstOrDefault(c =>
            c.GetParameters() is [{ ParameterType: var first }, .. var rest]
            && first == typeof(CancellationToken)
            && rest.All(p => p.HasDefaultValue));

    /// <summary>
    /// Flip the token MSTest checks before each test, on the caller's thread, so the test after a failing one
    /// doesn't start. CancelAsync sets the flag now and runs the token's one callback (MSTest's own cancel, which
    /// fires the tests' <c>TestContext</c> tokens) on the thread pool, not on the adapter's test thread that
    /// called the bail. A no-op for other adapters, and once the run is over. The returned task, which never
    /// faults, completes when that callback has run, so the caller's settle wait covers it as it covers Cancel().
    /// </summary>
    public Task RequestStop()
    {
        try
        {
            return stop?.CancelAsync().ContinueWith(
                static _ =>
                {
                },
                TaskScheduler.Default) ?? Task.CompletedTask;
        }
        catch (ObjectDisposedException)
        {
            return Task.CompletedTask;
        }
    }

    /// <summary>Stop the run. May throw once the run is over and disposed; callers swallow it.</summary>
    public void Cancel()
    {
        try
        {
            Executor.Cancel();
        }
        finally
        {
            stop?.Cancel();
        }
    }

    public void Dispose() => stop?.Dispose();
}

/// <summary>
/// NUnit 3.x can load its framework only once per process. <c>InternalTrace.Initialize</c>
/// sets a static <c>Initialized</c> flag, and with tracing off (the adapter's default) it creates
/// no writer; every later call takes the "already initialised" branch and writes to that null
/// writer. Each FrameworkController calls it, and the adapter builds one per discovery and per
/// RunTests, so the first run after discovery threw a NullReferenceException. testhost never
/// noticed: it loads the framework once per process. This host loads it for discovery and again
/// for the baseline, every mutant and every cold one-shot, so it clears the flag before each
/// load, which leaves the framework exactly as a fresh process would. Only <c>Initialize</c> reads
/// the flag. NUnit 4 made <c>Initialized</c> mean "has a writer" (a getter with no setter), so it
/// is never touched.
/// </summary>
internal static class NUnit3TraceLatch
{
    private static readonly List<Action<bool>> setters = new();
    private static int tracking;

    /// <summary>Watch for NUnit framework loads in any load context, from now on and already done.</summary>
    internal static void Track()
    {
        if (Interlocked.Exchange(ref tracking, 1) == 1)
        {
            return;
        }

        AppDomain.CurrentDomain.AssemblyLoad += (_, e) => Consider(e.LoadedAssembly);
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Consider(asm);
        }
    }

    /// <summary>Clear the latch on every NUnit 3 framework loaded so far; a no-op for any other framework.
    /// Best-effort per copy: a reset that throws must not stop the others or fail the discovery or run
    /// it precedes (it can only leave that copy as it was, which is the old NRE at worst).</summary>
    internal static void Reset()
    {
        lock (setters)
        {
            foreach (var set in setters)
            {
                try
                {
                    set(false);
                }
                catch (Exception) { }
            }
        }
    }

    private static void Consider(Assembly asm)
    {
        if (!string.Equals(asm.GetName().Name, "nunit.framework", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            // NUnit 3: `public static bool Initialized { get; private set; }`. NUnit 4: getter only.
            if (asm.GetType("NUnit.Framework.Internal.InternalTrace")?.GetProperty(
                    "Initialized",
                    BindingFlags.Public | BindingFlags.Static)?.GetSetMethod(nonPublic: true) is { } setter)
            {
                var set = setter.CreateDelegate<Action<bool>>();
                lock (setters)
                {
                    setters.Add(set);
                }
            }
        }
        catch (Exception)
        {
            // A framework shape we don't recognise: leave it alone rather than fail the load.
        }
    }
}

/// <summary>The loaded VSTest adapter surface of a test dir: every *TestAdapter.dll's discoverers plus executors keyed
/// by ExtensionUri (a multi-adapter dir routes each TestCase back to its owner).</summary>
internal sealed class AdapterSet
{
    /// <summary>Keyed by <see cref="Uri"/>, compared as URIs: a case carries its executor's URI as a
    /// <see cref="Uri"/>, which prints <c>executor://NUnit3TestExecutor</c> as <c>executor://nunit3testexecutor/</c>,
    /// so a lookup by that string misses the attribute's spelling.</summary>
    private readonly Dictionary<Uri, Type> executorsByUri = new();
    private readonly List<string> names = new();

    public List<ITestDiscoverer> Discoverers
    {
        get;
    } = new();

    public string Names => string.Join(", ", names);

    /// <summary>Load each adapter file into the default context, which in the suite's own process holds the suite's
    /// own copies of everything an adapter references.</summary>
    public static AdapterSet Load(IReadOnlyList<string> adapterFiles)
    {
        var set = new AdapterSet();
        foreach (var file in adapterFiles)
        {
            Type[] types;
            try
            {
                var asm = AssemblyLoadContext.Default.LoadFromAssemblyPath(file);
                try
                {
                    types = asm.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    types = ex.Types.Where(t => t is not null).Cast<Type>().ToArray();
                }
            }
            catch
            {
                continue; // native or unloadable: a *TestAdapter.dll that isn't a managed adapter
            }
            bool any = false;
            foreach (var t in types.Where(t => t is { IsClass: true, IsAbstract: false }))
            {
                if (typeof(ITestDiscoverer).IsAssignableFrom(t))
                {
                    set.Discoverers.Add((ITestDiscoverer)Activator.CreateInstance(t)!);
                    any = true;
                }

                if (typeof(ITestExecutor).IsAssignableFrom(t)
                    && Uri.TryCreate(t.GetCustomAttribute<ExtensionUriAttribute>()?.ExtensionUri, UriKind.Absolute,
                        out var uri))
                {
                    set.executorsByUri.TryAdd(uri, t);
                    any = true;
                }
            }
            if (any)
            {
                set.names.Add(Path.GetFileName(file));
            }
        }

        if (set.Discoverers.Count == 0 || set.executorsByUri.Count == 0)
        {
            throw new InvalidOperationException(
                "no VSTest adapter (ITestDiscoverer + ITestExecutor in a *TestAdapter.dll) found beside the tests");
        }

        return set;
    }

    /// <summary>The executor that owns <paramref name="tc"/>. With one adapter, that one runs everything. With
    /// several, a case no executor claims stops the run: handed to another adapter's executor, it fails there in that
    /// adapter's own terms.</summary>
    public Type ExecutorTypeFor(TestCase tc)
    {
        if (tc.ExecutorUri is { } u && executorsByUri.TryGetValue(u, out var t))
        {
            return t;
        }

        return executorsByUri.Count == 1
            ? executorsByUri.Values.First()
            : throw new InvalidOperationException(
                $"no VSTest adapter here runs {tc.FullyQualifiedName}: its executor is {tc.ExecutorUri}, and the "
                + $"adapters loaded ({Names}) run {string.Join(", ", executorsByUri.Keys)}");
    }
}

/// <summary>Translates the VSTest adapter callbacks into the host's sink. CaseStarting and CaseFinished bracket each
/// case, which is how the host attributes coverage: execution is serial.</summary>
internal sealed class RunHandle : IFrameworkHandle
{
    private readonly IMutatoRunSink sink;
    private readonly VsTestDriver driver;
    /// <summary>Suppress adapter log passthrough (mutant RUNs fail tests by design).</summary>
    private readonly bool quiet;

    public RunHandle(IMutatoRunSink sink, VsTestDriver driver, bool quiet)
    {
        this.sink = sink;
        this.driver = driver;
        this.quiet = quiet;
    }

    public bool EnableShutdownAfterTestRun
    {
        get; set;
    }

    public void RecordStart(TestCase testCase) =>
        sink.CaseStarting(driver.Uid(testCase), testCase.DisplayName, driver.ClassOf(testCase));

    public void RecordEnd(TestCase testCase, TestOutcome outcome) => sink.CaseFinished(driver.Uid(testCase));

    public void RecordResult(TestResult testResult)
    {
        var uid = driver.Uid(testResult.TestCase);
        if (testResult.Outcome == TestOutcome.Passed)
        {
            sink.Result(uid, passed: true, testResult.Duration.TotalMilliseconds, null);
        }
        else if (testResult.Outcome == TestOutcome.Failed)
        {
            sink.Result(uid, passed: false, testResult.Duration.TotalMilliseconds,
                testResult.TestCase.DisplayName + " — "
                + (testResult.ErrorMessage ?? "(failure, details unavailable)").ReplaceLineEndings(" ¶ "));
        }
        else
        {
            // Skipped/None/NotFound: neither passed nor failed, as on the other hosts.
            sink.NonVerdict(uid, testResult.Duration.TotalMilliseconds);
        }
    }

    public void RecordAttachments(IList<AttachmentSet> attachmentSets)
    {
    }

    public int LaunchProcessWithDebuggerAttached(string filePath, string? workingDirectory, string? arguments,
        IDictionary<string, string?>? environmentVariables) => -1; // never debugging

    public void SendMessage(TestMessageLevel testMessageLevel, string message)
    {
        if (!quiet && testMessageLevel != TestMessageLevel.Informational)
        {
            driver.Stderr.WriteLine($"[vstest {testMessageLevel}] {message}");
        }
    }
}

// ---- stub VSTest plumbing (the host IS the platform, so these are all trivial) -------------

internal sealed class StubRunSettings : IRunSettings
{
    public StubRunSettings(string xml) => SettingsXml = xml;
    public string SettingsXml
    {
        get;
    }
    public ISettingsProvider? GetSettings(string? settingsName) => null;
}

internal sealed class StubDiscoveryContext : IDiscoveryContext
{
    public StubDiscoveryContext(string xml) => RunSettings = new StubRunSettings(xml);
    public IRunSettings? RunSettings
    {
        get;
    }
}

internal sealed class StubRunContext : IRunContext
{
    public StubRunContext(string xml) => RunSettings = new StubRunSettings(xml);
    public IRunSettings? RunSettings
    {
        get;
    }
    public bool KeepAlive => true;
    public bool InIsolation => false;
    public bool IsDataCollectionEnabled => false;
    public bool IsBeingDebugged => false;
    // MSTest roots a Deploy_<user> <timestamp> directory here on every run, and deletes it only when every test
    // passed: one per killed mutant. The run's own directory takes them, and goes when the run ends.
    public string? TestRunDirectory => EnvKnobs.RunTemp.Value is { Length: > 0 } dir && Directory.Exists(dir)
        ? dir
        : Path.GetTempPath();
    public string? SolutionDirectory => null;
    public ITestCaseFilterExpression? GetTestCaseFilter(IEnumerable<string>? supportedProperties,
        Func<string, TestProperty?> propertyProvider) => null; // scoping is explicit TestCase lists
}

/// <summary>Discovery's logger: writes to the stderr the driver held (see <see cref="VsTestDriver.Stderr"/>).</summary>
internal sealed class StderrLogger(TextWriter stderr) : IMessageLogger
{
    public void SendMessage(TestMessageLevel testMessageLevel, string message)
    {
        if (testMessageLevel != TestMessageLevel.Informational)
        {
            stderr.WriteLine($"[vstest {testMessageLevel}] {message}");
        }
    }
}

internal sealed class CaseSink : ITestCaseDiscoverySink
{
    public List<TestCase> Cases
    {
        get;
    } = new();

    public void SendTestCase(TestCase discoveredTest)
    {
        lock (Cases)
        {
            Cases.Add(discoveredTest);
        }
    }
}
