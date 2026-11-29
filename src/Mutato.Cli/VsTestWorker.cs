using System.Reflection;
using System.Runtime.Loader;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;
using Mutato;

namespace Mutato.Cli;

/// <summary>
/// The warm host for VSTest-only suites (xUnit v2, NUnit, classic MSTest) — the LAST-RESORT
/// host, auto-selected only when neither xUnit v3's native runner nor a bindable MTP shim is
/// deployed (see <see cref="TestHostRegistry"/>). It skips vstest.console/testhost entirely:
/// the VSTest adapter beside the tests (*.testadapter.dll) implements ITestDiscoverer /
/// ITestExecutor from the stable ObjectModel ABI, so we load it IN-PROCESS and drive
/// RunTests directly against stub IRunContext/IFrameworkHandle implementations — tests then
/// run in this process, which is what mutant activation and coverage recording require.
/// Discovery happens ONCE per worker; each RUN passes the cached TestCase subset (adapters
/// carry their own state in TestCase properties, so nothing re-discovers — E33 measured
/// 0.5–2ms per scoped re-run). Coverage attribution has no cross-framework ambient context
/// (xUnit v2 has none at all), so the runsettings force SERIAL execution and "the current
/// test" is a static cell bracketed by RecordStart/RecordEnd (E33 probed genuinely-serial
/// execution under these settings, not just a serialized reporting channel).
/// The adapter ABI is synchronous, so both entry points run the tests on the calling
/// thread and complete their Tasks synchronously — the warm loop preserves that thread.
/// </summary>
internal sealed class VsTestHost : ITestHost
{
    private readonly AdapterSet adapters;
    private readonly List<TestCase> cases;
    private readonly Dictionary<string, TestCase> byUid;

    private VsTestHost(AdapterSet adapters, List<TestCase> cases)
    {
        this.adapters = adapters;
        this.cases = cases;
        byUid = cases.ToDictionary(VsTestWorker.Uid);
    }

    /// <summary>What the worker's last words say when discovery came back empty: the parent reads it
    /// (<see cref="WorkerPool.StartFailure"/>) to say so plainly instead of "worker failed to start".</summary>
    internal const string DiscoveredNoTests = "discovered 0 tests in ";

    public static VsTestHost Create(string testDll, TestSelection? selection)
    {
        var (adapters, cases) = AdapterSet.LoadAndDiscover(
            Path.GetDirectoryName(Path.GetFullPath(testDll))!,
            testDll,
            selection);
        if (cases.Count == 0)
        {
            // A silent 0-case baseline would score everything Survived; die pre-READY so the
            // orchestrator surfaces this stderr instead ("worker failed to start").
            Console.Error.WriteLine(
                $"VSTest host: [{adapters.Names}] {DiscoveredNoTests}{Path.GetFileName(testDll)}"
              + (selection is null ? "" : $" for {selection.Describe()}"));
            Environment.Exit(1);
        }
        MutantContext.CurrentTestResolver = VsTestWorker.CurrentUidResolver;
        return new VsTestHost(adapters, cases);
    }

    public int TestCount => cases.Count;
    public bool CanRecheck => true;
    public bool FailFastMayDropFailure => false; // the Handle records the failure before Cancel()

    public Task RunAllAsync(RunSink sink, CancellationToken ct)
    {
        VsTestWorker.RunCases(adapters, cases, new RunHandle(sink));
        return Task.CompletedTask;
    }

    public Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
        RunSink sink, CancellationToken ct)
    {
        var run = new List<TestCase>(uids.Count);
        foreach (var u in uids)
        {
            if (byUid.TryGetValue(u, out var c))
            {
                run.Add(c);
            }
        }
        // ITestExecutor has no fail-fast option, but it HAS Cancel() — wire the loop's token
        // (total budget, first-failure bail, overstay watchdog) to it. Our Handle records the
        // failure before the bail cancels, so (unlike TUnit --fail-fast) the verdict can't be
        // dropped by the teardown; no defensive re-run is needed.
        ExecutorRun? currentExec = null;
        Task? cancelling = null;

        void CancelRun()
        {
            // Cancel() runs OFF the thread that fired the token, as vstest.console calls it. The
            // first-failure bail fires inside RecordResult, on the adapter's own test thread, and
            // NUnit's Cancel() blocks until the run it stops has wound down: StopRun waits, up to
            // 5 s, for the engine's WorkItemTracker to see every started test finish. Inline, that
            // wait held the one thread that would finish them, so each kill stalled 5 s and
            // RunTests sometimes never returned (#83). NUnit then skipped Cancel() and ran every
            // covering test instead, each failing on the poisoned deadline: a Markdig kill that
            // failed at its third test still ran 7,200 more.
            // MSTest's stop flag is the exception: it is flipped here, before RecordResult returns, because a
            // queued Cancel() races the adapter's next test (on a loaded 4-core CI runner, five more ran first).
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
            MutantContext.ArmDeadline(1);
        }

        // Disposed before the wait below: a callback already running finishes, and none starts.
        using (ct.Register(CancelRun))
        {
            try
            {
                // Quiet: mutant runs fail tests by design — no adapter log passthrough.
                VsTestWorker.RunCases(
                    adapters,
                    run,
                    new RunHandle(sink, quiet: true),
                    ex => Volatile.Write(ref currentExec, ex),
                    ct);
            }
            catch (OperationCanceledException) { }
        }
        // The next run must not meet this one's cancel. NUnit's returns as the run it stopped
        // ends; the bound only keeps an adapter whose Cancel() hangs from stalling the lane.
        Volatile.Read(ref cancelling)?.Wait(VsTestWorker.CancelSettleMs);
        return Task.FromResult(default(HostRunOutcome));
    }
}

/// <summary>Static plumbing shared by <see cref="VsTestHost"/> and the cold one-shot:
/// the current-test cell, uid derivation, runsettings, and the executor loop.</summary>
internal static class VsTestWorker
{
    // The currently-executing test's uid, RecordStart/RecordEnd-bracketed — valid only
    // because execution is serial. Read by MutantContext.CurrentTestResolver at Hit time.
    private static string? currentUid;

    // The uid is the same on every thread, so each change is a test boundary for the coverage memo:
    // a hot loop then resolves each mutant once per test, not once per hit (#562).
    internal static void SetCurrentUid(string? uid)
    {
        Volatile.Write(ref currentUid, uid);
        MutantContext.TestChanged();
    }

    internal static Func<string?> CurrentUidResolver
    {
        get;
    } = () => Volatile.Read(ref currentUid);

    /// <summary>Uid = the adapter-assigned TestCase.Id: deterministic (hash of executor uri +
    /// source + FQN), so it matches across the coverage worker and every warm worker.</summary>
    internal static string Uid(TestCase tc) => tc.Id.ToString("N");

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
    // AssemblySelectLimit: NUnit3TestAdapter runs the WHOLE assembly when it is handed more than
    // 2,000 cases (its default), dropping the selection. A warm rerun of a mutant covered by
    // 2,001 of NodaTime's 25,000 tests then ran all 25,000, and --exclude-test-class stopped
    // excluding anything from a cold full-suite run (Markdig's MiscTests stress cases kept running).
    internal const string SettingsXml = """
        <RunSettings>
          <RunConfiguration>
            <DisableAppDomain>true</DisableAppDomain>
            <DisableParallelization>true</DisableParallelization>
            <CollectDataForEachTestSeparately>true</CollectDataForEachTestSeparately>
          </RunConfiguration>
          <NUnit>
            <NumberOfTestWorkers>0</NumberOfTestWorkers>
            <AssemblySelectLimit>2147483647</AssemblySelectLimit>
          </NUnit>
        </RunSettings>
        """;

    /// <summary>The cold-phase one-shot: run the (class-scoped) suite ONCE in this fresh
    /// process — MUTANT_ACTIVE_ID seeded the runtime state cells at load — and exit like a
    /// test runner: 0 all-passed, non-zero otherwise. Exists because a VSTest test app's
    /// auto-generated Main is EMPTY: `dotnet exec tests.dll` runs nothing and exits 0, which
    /// would score every cold .cctor mutant Survived.</summary>
    public static int RunCold(string testDll, TestSelection? selection)
    {
        try
        {
            var (adapters, cases) = AdapterSet.LoadAndDiscover(
                Path.GetDirectoryName(Path.GetFullPath(testDll))!,
                testDll,
                selection);
            if (cases.Count == 0)
            {
                // The warm worker discovered tests from this same deployment, so an empty
                // cold discovery means the mutant broke it — a kill, not an error.
                return 3;
            }

            var sink = new RunSink();
            RunCases(adapters, cases, new RunHandle(sink, quiet: true));
            Console.Error.WriteLine(ColdVerdict.FormatTestsRun(sink.Passed, sink.Failed));
            if (sink.FirstFailedUid is { } uid)
            {
                Console.Error.WriteLine(ColdVerdict.FormatKilledBy(uid, sink.FirstFailDetail));
            }
            return sink.Failed > 0 ? 2 : 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("VSTest cold run crashed: " + ex.Message);
            return 1; // non-zero = Killed — the mutant took the runner down with it
        }
    }

    /// <summary>How long a run waits, after RunTests returns, for its own Cancel() to finish.</summary>
    internal const int CancelSettleMs = 5000;

    /// <summary>Run <paramref name="run"/> through the owning executor(s) — a FRESH instance
    /// per call, because Cancel() latches on some adapters. RunTests blocks until the group
    /// completes; unexpected executor exceptions propagate (the worker dies, the orchestrator
    /// respawns and scores the mutant Killed — same policy as the xUnit v3 host). Once
    /// <paramref name="ct"/> is cancelled no further group starts: the token's own callback
    /// cancels the executor already running (MSTest 4's then throws OperationCanceledException
    /// out of RunTests, which the caller expects).</summary>
    internal static void RunCases(AdapterSet adapters, IReadOnlyList<TestCase> run, RunHandle handle,
        Action<ExecutorRun>? onExecutor = null, CancellationToken ct = default)
    {
        var ctx = new StubRunContext(SettingsXml);
        NUnit3TraceLatch.Reset();
        foreach (var group in run.GroupBy(adapters.ExecutorTypeFor))
        {
            using var exec = ExecutorRun.Create(group.Key);
            onExecutor?.Invoke(exec);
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
/// NUnit 3.x can load its framework only once per process (#642). <c>InternalTrace.Initialize</c>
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

/// <summary>The private load context for the VSTest adapter set — see <see cref="AdapterSet.Load"/>
/// for why. Shares the VSTest ObjectModel ABI (and Mutato's runtime + the framework/system stack)
/// with the host so the discoverer/executor/TestCase/IFrameworkHandle types unify across the
/// boundary; private-loads everything the test deployment carries (the target's
/// Microsoft.Testing.Platform*, the MSTest framework, the test assembly, the mutated target) so
/// their platform version is the TARGET's, free of the worker's Default-context TPA pin.</summary>
internal sealed class AdapterLoadContext : AssemblyLoadContext
{
    private readonly string testDir;

    public AdapterLoadContext(string testDir) : base("mutato-vstest-adapters", isCollectible: false) => this.testDir = testDir;

    protected override Assembly? Load(AssemblyName name)
    {
        // Share with the host (defer to Default): the VSTest ObjectModel ABI mutato drives, and
        // Mutato's own runtime surface. Everything else the target deploys loads privately here.
        if (name.Name is null
            || name.Name.StartsWith("Microsoft.VisualStudio.TestPlatform", StringComparison.Ordinal)
            || name.Name is "Mutato" or "Mutato.Runtime")
        {
            return null; // -> Default (shared identity)
        }

        var p = Path.Combine(testDir, name.Name + ".dll");
        return File.Exists(p) ? LoadFromAssemblyPath(p) : null; // else -> Default (system/runtime)
    }

    /// <summary>The suite's native libraries from its deps.json; see <see cref="SuiteNativeLibraries"/>.</summary>
    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = SuiteNativeLibraries.Resolve(unmanagedDllName);
        return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
    }
}

/// <summary>The loaded VSTest adapter surface of a test dir: every *testadapter*.dll's
/// discoverers plus executors keyed by ExtensionUri (a multi-adapter dir routes each
/// TestCase back to its owner). Our Microsoft.TestPlatform.ObjectModel is the one true copy —
/// adapters built against an older ObjectModel roll forward onto it (found >= requested),
/// the same policy the MTP host applies to its platform assemblies.</summary>
internal sealed class AdapterSet
{
    private readonly List<ITestDiscoverer> discoverers = new();
    private readonly Dictionary<string, Type> executorsByUri = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> names = new();

    public string Names => string.Join(", ", names);

    /// <summary>
    /// Discover with the two context strategies in order. First the isolated
    /// <see cref="AdapterLoadContext"/> (the default: MSTest/MTP suites NEED their platform
    /// assemblies private — see <see cref="Load"/>). If that finds nothing, retry with the
    /// whole adapter + test closure in the DEFAULT context: some adapters LoadFrom the test
    /// assembly into Default themselves (YoloDev's Expecto TestSdk), where the isolated
    /// context's framework types can never match the attribute types the scan materializes —
    /// discovery comes back empty rather than failing. Shared identity (plus a Resolving
    /// probe into the test dir, so the closure actually resolves there) is exactly what
    /// those adapters get under testhost. A 0-case tier-1 result is already fatal upstream,
    /// so the retry can only rescue.
    /// </summary>
    public static (AdapterSet Adapters, List<TestCase> Cases) LoadAndDiscover(
        string testDir,
        string testDll,
        TestSelection? selection)
    {
        NUnit3TraceLatch.Track();
        var isolated = Load(testDir);
        var cases = isolated.Discover(testDll, selection);
        if (cases.Count > 0)
        {
            return (isolated, cases);
        }

        InstallDefaultTestDirProbe(testDir);
        var shared = Load(testDir, sharedContext: true);
        var retry = shared.Discover(testDll, selection);
        return retry.Count > 0 ? (shared, retry) : (isolated, cases);
    }

    // Default-context fallback resolution into the test dir, for the shared-identity tier:
    // fires only for names NOTHING else resolved (mutato's own TPA pins always win first).
    private static readonly HashSet<string> probedDirs = new(StringComparer.OrdinalIgnoreCase);

    private static void InstallDefaultTestDirProbe(string testDir)
    {
        lock (probedDirs)
        {
            if (!probedDirs.Add(testDir))
            {
                return;
            }
        }

        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            var p = name.Name is null ? null : Path.Combine(testDir, name.Name + ".dll");
            if (p is null || !File.Exists(p))
            {
                return null;
            }

            // Best-effort: a native/corrupt dll (BadImageFormatException) or one whose identity
            // clashes with something already loaded (FileLoadException) must fall through as an
            // unresolved name. Throwing out of a Resolving handler propagates into the ORIGINAL
            // load, turning a probe miss into a discovery-killing exception.
            try
            {
                return ctx.LoadFromAssemblyPath(p);
            }
            catch (Exception)
            {
                return null;
            }
        };
    }

    public static AdapterSet Load(string testDir, bool sharedContext = false)
    {
        // The adapters (and everything they drag in — the target's Microsoft.Testing.Platform*, the
        // MSTest framework, the test assembly, the mutated target) load in a DEDICATED context, not
        // the worker's Default ALC. The worker runs as `dotnet exec Mutato.Cli.dll`, whose Default
        // TPA pins mutato's OWN bundled Microsoft.Testing.Platform (for the unrelated MTP host). An
        // MSTest-native/MTP suite references the TARGET's Platform version; if it differs from
        // mutato's pin, MSTest's discovery-time GetTypes hits a "manifest does not match"
        // FileLoadException and the worker dies before READY. You can't LoadFromAssemblyPath a
        // TPA-shadowed assembly into Default (the runtime refuses a second copy), so the target's
        // Platform can only bind in a private context. AdapterLoadContext shares the VSTest
        // ObjectModel ABI with the host (so ITestExecutor/TestCase/IFrameworkHandle unify) and
        // private-loads everything else from the test dir. The MTP host path never runs this, so it
        // is untouched. Coverage/activation still work across the boundary: MutantContext keeps all
        // its state in the process-global AppDomain data store (corlib types), not in per-ALC statics.
        var alc = sharedContext ? AssemblyLoadContext.Default : new AdapterLoadContext(testDir);
        var set = new AdapterSet();
        foreach (var file in TestHostRegistry.AdapterFiles(testDir))
        {
            Type[] types;
            try
            {
                var asm = alc.LoadFromAssemblyPath(file);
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
                continue; // native or unloadable — the *testadapter* name glob over-matched
            }
            bool any = false;
            foreach (var t in types.Where(t => t is { IsClass: true, IsAbstract: false }))
            {
                if (typeof(ITestDiscoverer).IsAssignableFrom(t))
                {
                    set.discoverers.Add((ITestDiscoverer)Activator.CreateInstance(t)!);
                    any = true;
                }

                if (typeof(ITestExecutor).IsAssignableFrom(t)
                    && t.GetCustomAttribute<ExtensionUriAttribute>()?.ExtensionUri is { } uri)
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

        if (set.discoverers.Count == 0 || set.executorsByUri.Count == 0)
        {
            throw new InvalidOperationException(
                $"no VSTest adapter (ITestDiscoverer + ITestExecutor in a *testadapter*.dll) found in {testDir}");
        }

        return set;
    }

    /// <summary>Discover once (each discoverer only claims its own framework's tests),
    /// scoped to <paramref name="selection"/> by the class each case belongs to (<see cref="ClassOf"/>).</summary>
    public List<TestCase> Discover(string testDll, TestSelection? selection)
    {
        var sink = new CaseSink();
        var ctx = new StubDiscoveryContext(VsTestWorker.SettingsXml);
        var logger = new StderrLogger();
        NUnit3TraceLatch.Reset();
        foreach (var d in discoverers)
        {
            d.DiscoverTests(new[] { testDll }, ctx, logger, sink);
        }

        IEnumerable<TestCase> cases = sink.Cases.DistinctBy(c => c.Id);
        if (selection is not null)
        {
            cases = cases.Where(c => selection.Matches(ClassOf(c)));
        }

        return cases.ToList();
    }

    /// <summary>The class a case belongs to: the <c>ManagedType</c> its adapter sets (NUnit and MSTest do), or else
    /// whatever its fully qualified name says, which a custom test name with a dot in it can mislead.</summary>
    internal static string? ClassOf(TestCase c) =>
        c.Properties.FirstOrDefault(p => p.Id == "TestCase.ManagedType") is { } managed
        && c.GetPropertyValue(managed) is string { Length: > 0 } type
            ? type
            : TestSelection.ClassOfQualifiedName(c.FullyQualifiedName);

    public Type ExecutorTypeFor(TestCase tc) =>
        tc.ExecutorUri is { } u && executorsByUri.TryGetValue(u.ToString(), out var t)
            ? t
            : executorsByUri.Values.First(); // single-adapter dirs (the norm) always land here safely
}

/// <summary>Translates the VSTest adapter callbacks into the shared <see cref="RunSink"/> —
/// plus the RecordStart/RecordEnd bracket that feeds coverage attribution, and the
/// IFrameworkHandle plumbing the adapters call back into.</summary>
internal sealed class RunHandle : IFrameworkHandle
{
    private readonly RunSink sink;
    /// <summary>Suppress adapter log passthrough (mutant RUNs fail tests by design).</summary>
    private readonly bool quiet;

    public RunHandle(RunSink sink, bool quiet = false)
    {
        this.sink = sink;
        this.quiet = quiet;
    }

    public bool EnableShutdownAfterTestRun
    {
        get; set;
    }

    public void RecordStart(TestCase testCase)
    {
        var uid = VsTestWorker.Uid(testCase);
        VsTestWorker.SetCurrentUid(uid);
        sink.CaseStarting(uid, testCase.DisplayName, AdapterSet.ClassOf(testCase));
    }

    public void RecordEnd(TestCase testCase, TestOutcome outcome)
    {
        VsTestWorker.SetCurrentUid(null);
        sink.CaseFinished(VsTestWorker.Uid(testCase));
    }

    public void RecordResult(TestResult testResult)
    {
        var uid = VsTestWorker.Uid(testResult.TestCase);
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
            // Skipped/None/NotFound: neither passed nor failed — matches the other hosts.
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
            Console.Error.WriteLine($"[vstest {testMessageLevel}] {message}");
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
    public string? TestRunDirectory => Path.GetTempPath();
    public string? SolutionDirectory => null;
    public ITestCaseFilterExpression? GetTestCaseFilter(IEnumerable<string>? supportedProperties,
        Func<string, TestProperty?> propertyProvider) => null; // scoping is explicit TestCase lists
}

internal sealed class StderrLogger : IMessageLogger
{
    public void SendMessage(TestMessageLevel testMessageLevel, string message)
    {
        if (testMessageLevel != TestMessageLevel.Informational)
        {
            Console.Error.WriteLine($"[vstest {testMessageLevel}] {message}");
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
