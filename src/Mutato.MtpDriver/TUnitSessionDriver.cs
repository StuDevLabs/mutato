using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Testing.Platform.Capabilities.TestFramework;
using Microsoft.Testing.Platform.CommandLine;
using Microsoft.Testing.Platform.Configurations;
using Microsoft.Testing.Platform.Extensions;
using Microsoft.Testing.Platform.Extensions.Messages;
using Microsoft.Testing.Platform.Extensions.OutputDevice;
using Microsoft.Testing.Platform.Extensions.TestFramework;
using Microsoft.Testing.Platform.Logging;
using Microsoft.Testing.Platform.Messages;
using Microsoft.Testing.Platform.OutputDevice;
using Microsoft.Testing.Platform.Requests;
using Microsoft.Testing.Platform.Services;
using Microsoft.Testing.Platform.TestHost;
using Mutato.HostContract;

// ExecuteRequestContext's public constructor, IExecuteRequestCompletionNotifier and IClientInfo are marked
// experimental (TPEXP): they are how a test host hands a framework its request and says who started it, which
// is exactly what this driver does.
#pragma warning disable TPEXP

namespace Mutato.MtpDriver;

/// <summary>
/// The test side of the in-process TUnit host (<c>--host tunit-runner</c>): TUnit's own framework,
/// driven session by session without a Microsoft.Testing.Platform application.
///
/// TUnit registers its engine with MTP as an <see cref="ITestFramework"/>. This driver constructs that
/// framework once and calls it the way MTP's test host would: create a session, execute one run request
/// filtered to the selected uids, close the session. Every run therefore goes through TUnit's real
/// engine (hooks, injection, data sources, skips, retries, timeouts, dependencies, parallel constraints),
/// and skips only what MTP adds per run: building the application, parsing the command line, and the
/// extension and reporting pipeline. Results come back as the same TestNodeUpdateMessages MTP sees.
///
/// What this binds that is not public, all checked when the driver is built so a mismatch falls back
/// before any run: TUnit's framework and extension types (internal classes with public constructors,
/// stable since TUnit 1.6x), and MTP's service provider and session contexts (internal constructors,
/// stable across MTP 2.3 to 2.5).
///
/// A sequential run with uids keeps the given order coarsely: it runs the tests in sessions whose measured
/// cost doubles, in that order. TUnit's scheduler orders the tests within one session itself (global
/// [NotInParallel] tests last), and mutato orders covering tests fastest-first so a kill is found early;
/// a kill then costs at most about twice what strict order would, in about log2 sessions. Each session
/// runs the session, assembly and class hooks its tests need, as a command-line run of them would.
/// </summary>
public sealed class TUnitSessionDriver : IMutatoTUnitDriver
{
    // Below this a session's own cost (about 1 ms on Kevlar) dominates, so cheap tests share one.
    private const double MinimumSessionMs = 5;

    // Each test's last measured duration, from the coverage pass and every run since.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, double> _costMs = new(
        StringComparer.Ordinal);

    private readonly ITestFramework _framework;
    private readonly Func<SessionUid, object> _newSessionContext;
    private readonly Func<SessionUid, CancellationToken, CreateTestSessionContext> _newCreateContext;
    private readonly Func<SessionUid, CancellationToken, CloseTestSessionContext> _newCloseContext;
    private readonly ServiceHost _services;
    private readonly Func<string?> _currentTest;
    private readonly System.Collections.IDictionary? _contextRegistry;
    private Dictionary<string, (string DisplayName, string? ClassName)> _tests = new(StringComparer.Ordinal);
    private List<string>? _classTestIds;
    private RunBus? _currentRun;

    public TUnitSessionDriver(string testDll)
    {
        var path = Path.GetFullPath(testDll);
        var testAssembly = MtpTestDriver.LoadInOwnContext(path);
        Assembly.SetEntryAssembly(testAssembly);

        // The source generator registers the suite's tests and hooks from a module initializer. Run it
        // before the engine looks (see TUnitShim.Prime for what happens otherwise).
        RuntimeHelpers.RunModuleConstructor(testAssembly.ManifestModule.ModuleHandle);

        var engine = MtpTestDriver.LoadInOwnContext(Path.Combine(Path.GetDirectoryName(path)!, "TUnit.Engine.dll"));
        var frameworkType = Required(
            engine.GetType("TUnit.Engine.Framework.TUnitTestFramework"),
            "TUnit.Engine.Framework.TUnitTestFramework");
        var extensionType = Required(
            engine.GetType("TUnit.Engine.Framework.TUnitExtension"),
            "TUnit.Engine.Framework.TUnitExtension");

        var platform = typeof(ITestFramework).Assembly;
        _services = new ServiceHost(platform);
        _newSessionContext = Constructor<SessionUid, object>(
            platform,
            "Microsoft.Testing.Platform.TestHost.TestSessionContext");
        _newCreateContext = Constructor<SessionUid, CancellationToken, CreateTestSessionContext>(platform);
        _newCloseContext = Constructor<SessionUid, CancellationToken, CloseTestSessionContext>(platform);

        var extension = (IExtension)Activator.CreateInstance(extensionType)!;
        _framework = (ITestFramework)Activator.CreateInstance(
            frameworkType,
            extension,
            _services.Provider,
            new TestFrameworkCapabilities())!;

        var core = Assembly.Load(new AssemblyName("TUnit.Core"));
        _currentTest = BuildTestContextResolver(core);

        // TUnit registers every test context it builds in a static map and removes one only when its test
        // finishes running. A test a session builds but never runs (all of discovery; the rest of a
        // selected test's class under a uid filter) stays registered, and pins its whole session: about
        // 5 MB per session on Kevlar, which made every forced GC in a long-lived worker slower. Optional:
        // a TUnit without the map, or with another shape, just keeps its contexts.
        _contextRegistry = core.GetType("TUnit.Core.TestContext")?.GetField(
            "_testContextsByGuid",
            BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as System.Collections.IDictionary;
    }

    public int TestCount => _classTestIds?.Count ?? _tests.Count;

    public async Task DiscoverAsync(string? testClass)
    {
        var bus = new RunBus(sink: null, this);
        await RunSessionAsync(session => new DiscoverTestExecutionRequest(session), bus, CancellationToken.None);
        _tests = bus.Discovered;

        if (testClass is not null)
        {
            _classTestIds = [.. _tests.Where(x => x.Value.ClassName == testClass).Select(x => x.Key)];
        }
    }

    public Func<string?> BuildCurrentTestResolver() => _currentTest;

    public Func<string?> BuildRunningTestResolver() => () => Volatile.Read(ref _currentRun)?.SoleRunningTestId;

    public void AbandonRun(Action woke)
    {
        if (Volatile.Read(ref _currentRun) is { } bus)
        {
            bus.Abandon(woke);
            Interlocked.CompareExchange(ref _currentRun, null, bus);
        }
    }

    public string? DisplayName(string uid) => _tests.TryGetValue(uid, out var test) ? test.DisplayName : null;

    public async Task<(bool Cancelled, bool SawFailure)> RunTestsAsync(IReadOnlyList<string> uids, bool failFast, bool sequential,
        IMutatoRunSink sink, CancellationToken ct)
    {
        IReadOnlyList<string>? selected = uids.Count > 0
            ? [.. uids.Where(_tests.ContainsKey)]
            : _classTestIds;

        _services.Options.Set(failFast, sequential);
        var bus = new RunBus(sink, this);
        Volatile.Write(ref _currentRun, bus);
        try
        {
            if (sequential && uids.Count > 0)
            {
                // The given order, in sessions whose measured cost doubles: TUnit orders the tests inside a
                // session itself, so a session holds only tests that together cost no more than all the
                // sessions before it. A kill then costs at most about twice what strict order would, while
                // the number of sessions (each pays discovery and hooks) stays logarithmic.
                var start = 0;
                var budget = 0.0;
                while (start < selected!.Count)
                {
                    if (ct.IsCancellationRequested || (failFast && bus.SawFailure))
                    {
                        break;
                    }

                    var end = start;
                    var cost = 0.0;
                    do
                    {
                        cost += CostOf(selected[end]);
                        end++;
                    }
                    while (end < selected.Count && cost + CostOf(selected[end]) <= Math.Max(budget, MinimumSessionMs));

                    var slice = selected.Skip(start).Take(end - start).ToArray();
                    await RunSessionAsync(session => new RunTestExecutionRequest(session, Filter(slice)), bus, ct);
                    budget += cost;
                    start = end;
                }
            }
            else if (selected is null || selected.Count > 0)
            {
                await RunSessionAsync(
                    session => selected is null
                        ? new RunTestExecutionRequest(session)
                        : new RunTestExecutionRequest(session, Filter(selected)),
                    bus,
                    ct);
            }
        }
        finally
        {
            // Only its own: an abandoned run that ends late must not clear the run in progress.
            Interlocked.CompareExchange(ref _currentRun, null, bus);
        }

        if (bus.Abandoned)
        {
            return (true, false);
        }

        // A selected test that reported nothing could not be built: its data source or constructor threw
        // under the mutant, and a run filtered by uid drops such a test without a result (TUnit gives it a
        // different id). A whole-suite run reports it as a failed test, so this run does too. Only when the
        // run finished on its own: fail-fast and cancellation leave tests unreported for other reasons.
        if (uids.Count > 0 && !ct.IsCancellationRequested && !bus.SawFailure && !bus.TornDown)
        {
            foreach (var uid in selected!)
            {
                if (!bus.Reported.Contains(uid))
                {
                    bus.FailUnreported(uid);
                }
            }
        }

        return (ct.IsCancellationRequested, bus.SawFailure);
    }

    private async Task RunSessionAsync(
        Func<TestSessionContext, TestExecutionRequest> request,
        RunBus bus,
        CancellationToken ct)
    {
        var uid = new SessionUid(Guid.NewGuid().ToString());
        var session = (TestSessionContext)_newSessionContext(uid);
        await _framework.CreateTestSessionAsync(_newCreateContext(uid, ct));
        try
        {
            var completion = new Completion();
            await _framework.ExecuteRequestAsync(new ExecuteRequestContext(request(session), bus, completion, ct));

            // The session finished on its own, so a test it started but never reported lost its result (TUnit
            // before 1.67 did that to every failure without a client info). Fail it rather than let it vanish
            // from the run, or stay the running test into the next session.
            bus.FailStillRunning();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // TUnit before 1.76 throws when its own fail-fast stops the run, and drops the failing test's
            // result on the way (fixed upstream in #7115). The test still in progress is the one that failed.
            bus.FailFastTornDown();
        }
        catch (OperationCanceledException)
        {
            // The caller's token stopped the run; TUnit re-throws it, as MTP expects.
        }
        finally
        {
            if (bus.Abandoned)
            {
                // An abandoned session that ends after all: its stuck test returned. Another run's session
                // may be live by now, and its contexts are in the map.
                bus.Woke();
                await _framework.CloseTestSessionAsync(_newCloseContext(uid, CancellationToken.None));
            }
            else
            {
                await _framework.CloseTestSessionAsync(_newCloseContext(uid, CancellationToken.None));

                // Between sessions nothing runs, so no context in the map is in use. A session abandoned
                // earlier may still hold some: they go too, and its stuck test keeps its own reference.
                _contextRegistry?.Clear();
            }
        }
    }

    // An unmeasured test counts as cheap: it runs early, as mutato's order already put it.
    private double CostOf(string uid) => _costMs.TryGetValue(uid, out var ms) ? ms : 1;

    internal void RecordCost(string uid, double ms) => _costMs[uid] = ms;

    private static TestNodeUidListFilter Filter(IReadOnlyList<string> uids)
        => new([.. uids.Select(x => new TestNodeUid(x))]);

    private static T Required<T>(T? value, string name) where T : class
        => value ?? throw new MissingMemberException($"TUnit binding: {name} not found");

    // TestContext.Current?.Metadata.TestDetails.TestId on current TUnit, TestContext.Current?.TestDetails.TestId on
    // older. Compiled, as on the MTP host: it runs at every coverage hit.
    private static Func<string?> BuildTestContextResolver(Assembly core)
    {
        var context = Required(core.GetType("TUnit.Core.TestContext"), "TUnit.Core.TestContext");
        var current = Required(
            context.GetProperty("Current", BindingFlags.Public | BindingFlags.Static),
            "TestContext.Current");
        var resolve = context.GetProperty("Metadata", BindingFlags.Public | BindingFlags.Instance) is null
            ? FrameworkShim.CompileChain(current, "TestDetails", "TestId")
            : FrameworkShim.CompileChain(current, "Metadata", "TestDetails", "TestId");

        return () =>
        {
            try
            {
                return resolve();
            }
            catch
            {
                return null;
            }
        };
    }

    private static Func<TArg, TResult> Constructor<TArg, TResult>(Assembly assembly, string typeName)
    {
        var type = Required(assembly.GetType(typeName), typeName);
        var ctor = Required(
            type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, [typeof(TArg)]),
            typeName + "(" + typeof(TArg).Name + ")");
        return arg => (TResult)ctor.Invoke([arg]);
    }

    private static Func<TArg1, TArg2, TResult> Constructor<TArg1, TArg2, TResult>(Assembly assembly)
    {
        var ctor = Required(typeof(TResult).GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            [typeof(TArg1), typeof(TArg2)]),
            typeof(TResult).Name + " constructor");
        return (a, b) => (TResult)ctor.Invoke([a, b]);
    }

    private sealed class Completion : IExecuteRequestCompletionNotifier
    {
        public void Complete()
        {
        }
    }

    /// <summary>
    /// MTP's service provider, holding what TUnit's framework reads from it: options, configuration,
    /// logging and output. TUnit resolves these through MTP's extension methods, which require MTP's own
    /// (internal) provider type, so this builds one.
    /// </summary>
    private sealed class ServiceHost
    {
        public ServiceHost(Assembly platform)
        {
            var providerType = Required(
                platform.GetType("Microsoft.Testing.Platform.Services.ServiceProvider"),
                "MTP ServiceProvider");
            Provider = (IServiceProvider)Activator.CreateInstance(providerType, nonPublic: true)!;
            var add = Required(
                providerType.GetMethod(
                    "AddService",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    [typeof(object), typeof(bool)]),
                "ServiceProvider.AddService");
            foreach (var service in new object[]
            {
                Options,
                new Configuration(),
                new NullLoggerFactory(),
                new NullOutputDevice(),
                ConsoleClient.Create()
            })
            {
                add.Invoke(Provider, [service, false]);
            }
        }

        public IServiceProvider Provider
        {
            get;
        }

        public RunOptions Options
        {
            get;
        } = new();
    }

    /// <summary>The command line TUnit sees: fail-fast and a parallelism of one, set per run.</summary>
    private sealed class RunOptions : ICommandLineOptions
    {
        private volatile bool _failFast;
        private volatile bool _sequential;

        public void Set(bool failFast, bool sequential)
        {
            _failFast = failFast;
            _sequential = sequential;
        }

        public bool IsOptionSet(string optionName) => TryGetOptionArgumentList(optionName, out _);

        public bool TryGetOptionArgumentList(
            string optionName,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string[]? arguments)
        {
            arguments = optionName switch
            {
                "fail-fast" when _failFast => [],
                "maximum-parallel-tests" when _sequential => ["1"],
                "disable-logo" => [],
                _ => null,
            };

            return arguments is not null;
        }
    }

    private sealed class Configuration : IConfiguration
    {
        private readonly string _results = Path.Combine(Path.GetTempPath(), "mutato-tunit-results");

        public string? this[string key] => key switch
            {
                "platformOptions:resultDirectory" => _results,
                "platformOptions:currentWorkingDirectory" => Directory.GetCurrentDirectory(),
                _ => null,
            };
    }

    /// <summary>
    /// Says the run was started from a console, as <c>dotnet test</c> does. TUnit before 1.67 reads this
    /// unguarded when it reports a failure; without it, the failure is never published. A proxy rather than
    /// a class, because the interface grows between MTP versions (2.4 added Capabilities), and a class built
    /// against one MTP fails to load against the suite's own. Members other than the id and version return
    /// null.
    /// </summary>
    public class ConsoleClient : DispatchProxy
    {
        public static IClientInfo Create() => DispatchProxy.Create<IClientInfo, ConsoleClient>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_Id" => "testingplatform-console",
            "get_Version" => "1.0.0",
            _ => null,
        };
    }

    private sealed class NullLoggerFactory : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => NullLogger.Instance;
    }

    private sealed class NullLogger : ILogger
    {
        public static readonly NullLogger Instance = new();

        public Task LogAsync<TState>(
            LogLevel logLevel,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) => Task.CompletedTask;

        public void Log<TState>(
            LogLevel logLevel,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
        }

        public bool IsEnabled(LogLevel logLevel) => false;
    }

    private sealed class NullOutputDevice : IOutputDevice
    {
        public Task DisplayAsync(
            IOutputDeviceDataProducer producer,
            IOutputDeviceData data,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// MTP's message bus for one run: discovery records each test; a run turns each test's in-progress
    /// and terminal updates into the host's sink calls, and tracks which tests are running so the host can
    /// name the one running test from any thread.
    /// </summary>
    private sealed class RunBus(IMutatoRunSink? sink, TUnitSessionDriver driver) : IMessageBus
    {
        private readonly Dictionary<string, long> _running = new(StringComparer.Ordinal);
        private volatile string? _sole;
        private HashSet<string>? _stuck;
        private Action? _woke;
        private volatile bool _abandoned;

        /// <summary>The run was given up on (#534): nothing it reports reaches the sink any more.</summary>
        public bool Abandoned => _abandoned;

        public void Abandon(Action woke)
        {
            lock (_running)
            {
                _stuck = [.. _running.Keys];
                _woke = woke;
                _abandoned = true;
                _sole = null;
            }
        }

        /// <summary>The abandoned run did something again: says so once.</summary>
        public void Woke() => Interlocked.Exchange(ref _woke, null)?.Invoke();

        public Dictionary<string, (string DisplayName, string? ClassName)> Discovered
        {
            get;
        } = new(StringComparer.Ordinal);

        public bool SawFailure
        {
            get; private set;
        }

        public HashSet<string> Reported
        {
            get;
        } = new(StringComparer.Ordinal);

        public bool TornDown
        {
            get; private set;
        }

        public void FailFastTornDown()
        {
            TornDown = true;
            string[] inProgress;
            lock (_running)
            {
                inProgress = [.. _running.Keys];
            }

            foreach (var uid in inProgress)
            {
                Finish(
                    uid,
                    passed: false,
                    "failed: TUnit's fail-fast stopped the session before reporting this test's result");
            }

            SawFailure = true;
        }

        public void FailStillRunning()
        {
            string[] inProgress;
            lock (_running)
            {
                inProgress = [.. _running.Keys];
            }

            foreach (var uid in inProgress)
            {
                Finish(uid, passed: false, "failed: TUnit started this test but never reported its result");
            }
        }

        public void FailUnreported(string uid)
            => Finish(
                uid,
                passed: false,
                "the test produced no result: it could not be built under this mutant (a data source or constructor threw)");

        public string? SoleRunningTestId => _sole;

        public Task PublishAsync(IDataProducer dataProducer, IData data)
        {
            if (data is not TestNodeUpdateMessage { TestNode: var node })
            {
                return Task.CompletedTask;
            }

            var uid = node.Uid.Value;
            var state = node.Properties.SingleOrDefault<TestNodeStateProperty>();
            if (_abandoned)
            {
                // A test starting, or a result for a test that was stuck when the run was abandoned, means the
                // stuck code ran on. A queued test cancelled without running says nothing.
                if (state is InProgressTestNodeStateProperty || (_stuck?.Contains(uid) ?? false))
                {
                    Woke();
                }

                return Task.CompletedTask;
            }

            switch (state)
            {
                case DiscoveredTestNodeStateProperty:
                    var method = node.Properties.SingleOrDefault<TestMethodIdentifierProperty>();
                    var className = method is null
                        ? null
                        : string.IsNullOrEmpty(method.Namespace)
                            ? method.TypeName
                            : $"{method.Namespace}.{method.TypeName}";
                    Discovered[uid] = (node.DisplayName, className);
                    break;
                case InProgressTestNodeStateProperty:
                    lock (_running)
                    {
                        _running[uid] = Stopwatch.GetTimestamp();
                        _sole = _running.Count == 1 ? uid : null;
                    }

                    sink?.CaseStarting(uid, driver.DisplayName(uid) ?? node.DisplayName);
                    break;
                case PassedTestNodeStateProperty:
                    Finish(uid, passed: true, detail: null);
                    break;
                case FailedTestNodeStateProperty f:
                    Finish(
                        uid,
                        passed: false,
                        (f.Explanation ?? f.Exception?.Message) ?? "(failure, details unavailable)");
                    break;
                case ErrorTestNodeStateProperty e:
                    Finish(
                        uid,
                        passed: false,
                        (e.Explanation ?? e.Exception?.Message) ?? "(failure, details unavailable)");
                    break;
                case TimeoutTestNodeStateProperty:
                    Finish(uid, passed: false, detail: null);
                    break;
                case SkippedTestNodeStateProperty:
                default:
                    if (state is not null)
                    {
                        Finish(uid, passed: null, detail: null);
                    }

                    break;
            }

            return Task.CompletedTask;
        }

        // passed: null for a result that is neither a pass nor a failure (skipped, cancelled).
        private void Finish(string uid, bool? passed, string? detail)
        {
            if (_abandoned)
            {
                return;
            }

            lock (Reported)
            {
                Reported.Add(uid);
            }

            double millis;
            bool started;
            lock (_running)
            {
                started = _running.Remove(uid, out var start);
                millis = started ? Stopwatch.GetElapsedTime(start).TotalMilliseconds : 0;
                _sole = null;
                foreach (var running in _running.Keys)
                {
                    _sole = _running.Count == 1 ? running : null;
                }
            }

            if (passed == false)
            {
                SawFailure = true;
                // Hosts write "name — detail": the baseline's diagnostics read the failing test from it.
                detail = $"{driver.DisplayName(uid) ?? uid} — {detail ?? "failed, with no detail"}";
            }

            if (started)
            {
                driver.RecordCost(uid, millis);
            }

            if (sink is null)
            {
                return;
            }

            if (passed is { } verdict)
            {
                sink.Result(uid, verdict, millis, detail);
            }
            else
            {
                sink.NonVerdict(uid, millis);
            }

            if (started)
            {
                sink.CaseFinished(uid);
            }
        }
    }
}
