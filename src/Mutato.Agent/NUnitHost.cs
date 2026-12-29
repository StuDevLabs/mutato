using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using Mutato;

namespace Mutato.Cli;

/// <summary>
/// The in-process NUnit host: drives the suite's own NUnit framework directly, through
/// <c>NUnit.Framework.Api.FrameworkController</c> and its <c>ITestAssemblyRunner</c>, instead of through the VSTest
/// adapter and NUnit's engine. The adapter builds an engine, a framework controller and a fresh load of the suite
/// before every run; here the suite is loaded ONCE per worker and each run executes directly on the calling thread
/// with an in-memory filter and listener, avoiding per-run OS thread creation and XML round-trips.
/// <para>
/// Version independence: every call binds the suite's own <c>nunit.framework</c> at runtime through corlib types
/// (<see cref="Action{T}"/>, strings, <see cref="IDictionary"/>, and lightweight dynamic interface proxies), so mutato
/// compiles against no NUnit at all and binds the suite's own copy (see <see cref="SuiteBoundLoadContext"/>). When an
/// unknown NUnit version changes the runner's reflection surface, the host falls back to
/// <c>FrameworkController.RunTests</c>, whose XML shape holds from NUnit 3.14 to 5.x (5.0 only drops <c>StopRun</c>'s
/// force flag). 3.14 is the floor because it is where an <c>&lt;or&gt;</c> of ids became a hash lookup (NUnit's
/// <c>InFilter</c>); before it, each id in the filter walks the test tree, which makes a mutant covered by thousands of
/// tests pay for it twice.
/// </para>
/// <para>
/// Settings follow what NUnit3TestAdapter passes, so tests see what <c>dotnet test</c> shows them: the
/// test directory as the work directory, synchronous events, the adapter's <c>{m}{a}</c> name pattern
/// (so display names, and the run history's killers, read the same), and no parallel workers. Two differences:
/// a FIXED random seed, so that <c>[Random]</c> arguments and the names built from them match in every worker of the
/// run (the adapter keeps a seed file beside the tests for the same reason), and <c>RunOnMainThread</c>, which runs
/// tests inline on the calling thread instead of spawning a new OS thread per run while still isolating async-local
/// and synchronization-context state per run.
/// </para>
/// <para>
/// Synchronous events: NUnit reports a test starting and finishing on the thread that runs it, before
/// and after its body, so the current-test cell coverage reads is exact, as on the VSTest host (which
/// asks for the same thing). Tests run one at a time.
/// </para>
/// </summary>
internal sealed class NUnitHost : ITestHost
{
    private readonly NUnitSuite suite;

    private NUnitHost(NUnitSuite suite) => this.suite = suite;

    public static NUnitHost Create(string testDll, TestSelection? selection)
    {
        // Loading the suite runs its data sources (TestCaseSource, ValueSource, fixture arguments), and here
        // it happens once per worker, not once per run as under the adapter. Record what only that reaches
        // so it counts as covered, under the "*" of a hit outside any test: the second unmutated pass won't
        // see it again, which sends its mutants to a cold run with the mutant active from the start.
        MutantContext.Recording = true;
        NUnitSuite suite;
        try
        {
            suite = NUnitSuite.Load(testDll, selection);
        }
        finally
        {
            MutantContext.Recording = false;
        }

        WarmHostLoop.ExitIfNoCases(suite.Cases.Count, $"NUnit host: [nunit.framework {suite.FrameworkVersion}]", testDll,
            selection);
        MutantContext.CurrentTestResolver = NUnitEvents.CurrentUidResolver;
        return new NUnitHost(suite);
    }

    public int TestCount => suite.Cases.Count;
    public bool CanRecheck => true;
    public bool FailFastMayDropFailure => false; // the bail is sink-driven; the failure is recorded first
    public bool ResetExecutionThread() => suite.ResetRunnerThread();

    public Task RunAllAsync(RunSink sink, CancellationToken ct)
    {
        suite.Run(suite.AllFilter, new NUnitEvents(suite, sink));
        return Task.CompletedTask;
    }

    public Task<HostRunOutcome> RunTestsAsync(IReadOnlyList<string> uids, int timeoutMs, bool failFast,
        RunSink sink, CancellationToken ct)
    {
        var filter = suite.FilterFor(uids);
        if (filter is null || ct.IsCancellationRequested)
        {
            return Task.FromResult(default(HostRunOutcome));
        }

        // The loop's token (total budget, first-failure bail, overstay watchdog) asks NUnit to stop: no further
        // test starts, and the one running finishes. Stop only sets the runner context's stop flag (no wait on the
        // run), so it is safe from the failing test's own thread, where the bail fires. The deadline is poisoned first,
        // which hurries that test along and doesn't wait on the framework's stop returning.
        using (ct.Register(() =>
        {
            MutantContext.ArmDeadline(1);
            suite.Stop();
        }))
        {
            suite.Run(filter, new NUnitEvents(suite, sink));
        }

        return Task.FromResult(default(HostRunOutcome));
    }

    /// <summary>The cold one-shot on the same driver: load the suite with the mutant already active, run it
    /// once and exit with the verdict, stopping at the first failure (see <see cref="ColdOneShot"/>).</summary>
    public static async Task<int> RunCold(string testDll, TestSelection? selection, TimeProvider time)
    {
        ColdOneShot.Prepare();
        var suite = NUnitSuite.Load(testDll, selection);
        if (suite.Cases.Count == 0)
        {
            return ColdVerdict.DiscoveryEmpty;
        }

        return await ColdOneShot.RunAsync(
            uid => suite.ByUid.TryGetValue(uid, out var c) ? c.Name : null,
            time,
            (sink, cts) =>
            {
                using (cts.Token.Register(suite.Stop))
                {
                    suite.Run(suite.AllFilter, new NUnitEvents(suite, sink));
                }

                return Task.FromResult(cts.IsCancellationRequested);
            });
    }
}

/// <summary>One NUnit test case as exploration saw it.</summary>
/// <param name="Id">NUnit's own id, valid only in this process: it numbers the tests as they load.</param>
/// <param name="Uid">Mutato's id for it, the same in every worker (<see cref="NUnitSuite.UidOf"/>).</param>
/// <param name="Name">The test's name, as the adapter shows it (its display name).</param>
/// <param name="ClassName">The fixture class's full name.</param>
internal sealed record NUnitCase(string Id, string Uid, string Name, string FullName, string? ClassName);

/// <summary>A filter for one NUnit run: either an in-memory <c>ITestFilter</c> for the direct runner or an XML
/// filter string for the <c>FrameworkController.RunTests</c> fallback.</summary>
internal sealed record NUnitFilter(object? Direct, string? Xml);

/// <summary>A suite loaded once through the framework's <c>FrameworkController</c>, by reflection.</summary>
internal sealed class NUnitSuite
{
    /// <summary>Any constant does: what matters is that every worker of a run gets the same one.</summary>
    internal const int RandomSeed = 1_663_663;

    private readonly DirectNUnitRunner? direct;
    private readonly Func<Action<string>, string, string>? runTestsXml;
    private readonly Action stopRun;
    private NUnitRunnerThread? runnerThread;

    public IReadOnlyList<NUnitCase> Cases
    {
        get;
    }

    public IReadOnlyDictionary<string, NUnitCase> ByUid
    {
        get;
    }

    public IReadOnlyDictionary<string, NUnitCase> ById
    {
        get;
    }

    /// <summary>The filter for a full pass: every runnable case, or every case the selection kept.</summary>
    public NUnitFilter AllFilter
    {
        get;
    }

    public Version? FrameworkVersion
    {
        get;
    }

    /// <summary>True when this suite drives <c>ITestAssemblyRunner</c> directly without XML round-trips.</summary>
    internal bool UsesDirectRunner => direct is not null;

    private NUnitSuite(DirectNUnitRunner? direct, Func<Action<string>, string, string>? runTestsXml, Action stopRun,
        List<NUnitCase> cases, NUnitFilter allFilter, Version? frameworkVersion)
    {
        this.direct = direct;
        this.runTestsXml = runTestsXml;
        this.stopRun = stopRun;
        Cases = cases;
        ByUid = cases.ToDictionary(c => c.Uid, StringComparer.Ordinal);
        ById = cases.ToDictionary(c => c.Id, StringComparer.Ordinal);
        AllFilter = allFilter;
        FrameworkVersion = frameworkVersion;
    }

    public static NUnitSuite Load(string testDll, TestSelection? selection)
    {
        var testPath = Path.GetFullPath(testDll);
        var testDir = Path.GetDirectoryName(testPath)!;
        Mutato.HostContract.TestFolderProbe.Install(testDir);
        try
        {
            // The suite's own NUnit: mutato ships none.
            var alc = IsolatedMtpHost.TestContext;
            var testAsm = Mutato.HostContract.TestEntry.Load(testPath, alc.LoadFromAssemblyPath, repoint: false);
            var framework = alc.LoadFromAssemblyName(new AssemblyName("nunit.framework"));
            var controllerType = framework.GetType("NUnit.Framework.Api.FrameworkController", throwOnError: true)!;
            var settings = new Dictionary<string, object>
            {
                ["NumberOfTestWorkers"] = 0,
                ["RunOnMainThread"] = true,
                ["SynchronousEvents"] = true,
                ["WorkDirectory"] = testDir,
                ["RandomSeed"] = RandomSeed,
                ["DefaultTestNamePattern"] = "{m}{a}",
            };
            // A class selection reaches NUnit's own load as well, so a fixture outside it is never built: its
            // TestCaseSources aren't evaluated, however slow. Explore still decides which cases run; this only
            // narrows what is built, and NUnit keeps the SetUpFixtures above the classes it is given.
            if (selection is { ByClass: true })
            {
                var loadNames = LoadNames(selection, TestSelection.CandidateClasses(testPath));
                if (loadNames.Count == 0)
                {
                    // Nothing selected. An empty LOAD would build every fixture (its sources too, however slow)
                    // only for Explore to drop them all, so the suite is empty without NUnit loading anything.
                    return new NUnitSuite(
                        direct: null,
                        (_, _) => "",
                        () =>
                        {
                        },
                        [],
                        new NUnitFilter(null, FilterOf([])),
                        framework.GetName().Version);
                }

                settings["LOAD"] = loadNames;
            }

            var controller = Activator.CreateInstance(controllerType, testAsm, "0-", settings)!;

            T Bind<T>(string name, params Type[] args) where T : Delegate =>
                (T)(controllerType.GetMethod(name, args)
                    ?? throw new MissingMethodException(controllerType.FullName, name)).CreateDelegate(
                    typeof(T),
                    controller);

            var load = Bind<Func<string>>("LoadTests");
            var explore = Bind<Func<string, string>>("ExploreTests", typeof(string));
            // NUnit 5 dropped the force flag: a stop is always cooperative there. Elsewhere it is false.
            Action fallbackStop = controllerType.GetMethod("StopRun", [typeof(bool)]) is { } withForce
                ? () => withForce.Invoke(controller, [false])
                : Bind<Action>("StopRun");

            load();
            var cases = Explore(explore("<filter/>"), selection);
            var direct = DirectNUnitRunner.TryBind(framework, controllerType, controller);
            if (direct is not null)
            {
                var all = selection is null
                    ? new NUnitFilter(direct.EmptyFilter, null)
                    : new NUnitFilter(direct.FilterOf(cases.Select(c => c.Id).ToList()), null);
                var stop = direct.CreateCooperativeStop() ?? fallbackStop;
                return new NUnitSuite(direct, null, stop, cases, all, framework.GetName().Version);
            }

            var run = Bind<Func<Action<string>, string, string>>("RunTests", typeof(Action<string>), typeof(string));
            // No selection: an empty filter, which is what the suite's own runner applies.
            var allXml = selection is null ? "<filter/>" : FilterOf(cases.Select(c => c.Id));
            return new NUnitSuite(null, run, fallbackStop, cases, new NUnitFilter(null, allXml),
                framework.GetName().Version);
        }
        catch (Exception ex) when (ex is TypeLoadException or MissingMemberException or FileLoadException
            or FileNotFoundException or InvalidCastException or ArgumentException or TargetInvocationException)
        {
            throw new InvalidOperationException(
                "the in-process NUnit host could not drive this suite's NUnit; --host vstest runs it through the "
                + $"VSTest adapter instead ({ex.GetType().Name}: {ex.Message})", ex);
        }
    }

    /// <summary>NUnit's <c>LOAD</c> list for a selection: each candidate class it keeps, by its metadata name
    /// (<c>Ns.Outer+Inner</c>). A generic class, or one nested in a generic, goes in twice, since NUnit versions
    /// match it differently: 3.14 by the metadata name (<c>Ns.Outer`1+Fixture`1</c>), 4.x and 5.x by the name cut
    /// at its first backtick (<c>Ns.Outer</c>). A name that matches too much only builds a fixture Explore then
    /// leaves out; one that matches too little would lose its tests.</summary>
    internal static List<string> LoadNames(TestSelection selection, IEnumerable<string> candidates)
    {
        var names = new List<string>();
        foreach (var name in candidates.Where(c => selection.Matches(c)))
        {
            names.Add(name);
            if (name.Contains('`'))
            {
                names.Add(name[..name.IndexOf('`')]);
            }
        }

        return names;
    }

    /// <summary>Retires the current test-execution thread (if dedicated) and moves subsequent runs onto a fresh
    /// dedicated thread so corrupted <c>[ThreadStatic]</c> state cannot linger across mutants.</summary>
    public bool ResetRunnerThread()
    {
        runnerThread?.Retire();
        runnerThread = new NUnitRunnerThread();
        return true;
    }

    /// <summary>One run over <paramref name="filter"/>; returns when it ends. Isolates ambient execution and
    /// synchronization context per run so <c>RunOnMainThread</c> leaves nothing behind on the calling thread.</summary>
    public void Run(NUnitFilter filter, NUnitEvents events)
    {
        if (runnerThread is { } thread)
        {
            thread.Invoke(() => RunIsolated(filter, events));
        }
        else
        {
            RunIsolated(filter, events);
        }
    }

    private void RunIsolated(NUnitFilter filter, NUnitEvents events)
    {
        var savedSyncCtx = SynchronizationContext.Current;
        var ec = ExecutionContext.Capture();
        try
        {
            if (ec is not null)
            {
                using (ec)
                {
                    ExecutionContext.Run(ec, static state =>
                    {
                        var (suite, f, ev) = ((NUnitSuite, NUnitFilter, NUnitEvents))state!;
                        suite.RunCore(f, ev);
                    }, (this, filter, events));
                }
            }
            else
            {
                RunCore(filter, events);
            }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(savedSyncCtx);
        }
    }

    private void RunCore(NUnitFilter filter, NUnitEvents events)
    {
        if (direct is not null && filter.Direct is not null)
        {
            direct.Run(filter.Direct, events);
        }
        else
        {
            runTestsXml!(events.OnEvent, filter.Xml!);
        }
    }

    /// <summary>Ask the run in progress to stop starting tests. A no-op when none is running.</summary>
    public void Stop()
    {
        try
        {
            stopRun();
        }
        catch (Exception)
        {
            // A stop that throws leaves the run going; the poisoned deadline and the watchdog still end it.
        }
    }

    /// <summary>The filter that runs exactly these cases, or null when none of them is known.</summary>
    public NUnitFilter? FilterFor(IReadOnlyList<string> uids)
    {
        var ids = new List<string>(uids.Count);
        foreach (var uid in uids)
        {
            if (ByUid.TryGetValue(uid, out var c))
            {
                ids.Add(c.Id);
            }
        }

        if (ids.Count == 0)
        {
            return null;
        }

        return direct is not null
            ? new NUnitFilter(direct.FilterOf(ids), null)
            : new NUnitFilter(null, FilterOf(ids));
    }

    /// <summary>An <c>&lt;or&gt;</c> of ids, which NUnit 3.14+ turns into one hash lookup per test.</summary>
    internal static string FilterOf(IEnumerable<string> ids)
    {
        var sb = new StringBuilder("<filter><or>");
        foreach (var id in ids)
        {
            sb.Append("<id>").Append(System.Security.SecurityElement.Escape(id)).Append("</id>");
        }

        return sb.Append("</or></filter>").ToString();
    }

    /// <summary>
    /// The runnable test cases in an <c>ExploreTests</c> result, in NUnit's order, that
    /// <paramref name="selection"/> keeps. An explicit case, or one under an explicit fixture, is left out:
    /// NUnit runs it only when a filter names it, and the full pass applies none, so it can never cover a
    /// mutant (and a selection by class must not start running it). A case's class is its fixture's: NUnit
    /// gives an inherited test the class that declares its method (<c>classname="Ns.BaseTests"</c> on
    /// <c>Ns.DerivedTests.Adds</c>), and a selection names the fixture that runs it.
    /// </summary>
    internal static List<NUnitCase> Explore(string xml, TestSelection? selection)
    {
        var cases = new List<NUnitCase>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        // Per open suite: whether it is explicit, the class of the fixture it is or sits in, and its own properties,
        // which NUnit puts before the tests under it and its category filter holds for them all.
        var suites = new Stack<(bool Explicit, string? Fixture, List<KeyValuePair<string, string>> Traits)>();
        NUnitCase? open = null;
        string? openMethod = null;
        var skipped = false;
        List<KeyValuePair<string, string>> openTraits = [];

        void Keep()
        {
            if (open is not null
                && (selection is null || selection.Matches(open.ClassName, openMethod,
                    openTraits.Concat(suites.SelectMany(s => s.Traits)))))
            {
                cases.Add(open);
            }

            open = null;
        }

        using var r = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { IgnoreWhitespace = true });
        while (r.Read())
        {
            if (r.NodeType == XmlNodeType.EndElement && r.LocalName == "test-suite")
            {
                suites.Pop();
                continue;
            }

            if (r.NodeType == XmlNodeType.EndElement && r.LocalName == "test-case")
            {
                skipped = false;
                Keep();
                continue;
            }

            if (skipped || r.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            if (r.LocalName == "property")
            {
                if (r.GetAttribute("name") is { } trait && r.GetAttribute("value") is { } value)
                {
                    (open is not null ? openTraits : suites.Count > 0 ? suites.Peek().Traits : []).Add(
                        new(trait, value));
                }

                continue;
            }

            var (underExplicit, fixture) = suites.Count > 0
                ? (suites.Peek().Explicit, suites.Peek().Fixture)
                : (false, null);
            var isExplicit = underExplicit || r.GetAttribute("runstate") == "Explicit";
            if (r.LocalName == "test-suite")
            {
                if (!r.IsEmptyElement)
                {
                    suites.Push((isExplicit,
                        r.GetAttribute("type") == "TestFixture" ? r.GetAttribute("classname") ?? fixture : fixture, []));
                }

                continue;
            }

            if (r.LocalName != "test-case")
            {
                continue;
            }

            if (isExplicit)
            {
                // With everything in it: its properties are its own, not its fixture's.
                skipped = !r.IsEmptyElement;
                continue;
            }

            var fullName = r.GetAttribute("fullname") ?? r.GetAttribute("name") ?? "";
            var className = fixture ?? r.GetAttribute("classname");
            var occurrence = seen[fullName] = seen.GetValueOrDefault(fullName) + 1;
            openMethod = r.GetAttribute("methodname");
            openTraits = [];
            open = new NUnitCase(
                r.GetAttribute("id") ?? "",
                UidOf(fullName, occurrence),
                r.GetAttribute("name") ?? fullName,
                fullName,
                className);
            if (r.IsEmptyElement)
            {
                Keep();
            }
        }

        return cases;
    }

    /// <summary>
    /// Mutato's id for a case: a hash of its full name, so it is the same in every worker and every run of a
    /// build (NUnit's own ids number the tests as they load, so one data source that yields a different count
    /// would shift every id after it). NUnit lets two cases share a full name (two identical argument rows);
    /// the second and later get their place among those of that name, in the order NUnit loads them.
    /// Hex only, like the VSTest host's ids: names carry tabs and spaces the protocol splits on. A repeat's place
    /// follows a NUL, which no name read from XML can hold, so a row whose own name ends in a line break and a
    /// number never hashes as another row's repeat.
    /// </summary>
    internal static string UidOf(string fullName, int occurrence)
    {
        var key = occurrence == 1 ? fullName : fullName + "\0" + occurrence.ToString(CultureInfo.InvariantCulture);
        // ToHexString + lower rather than .NET 9's ToHexStringLower: this file also builds into the net8.0 agent.
        return Convert.ToHexString(
            SHA256.HashData(Mutato.HostContract.TestText.HashBytes(key)),
            0,
            16).ToLowerInvariant();
    }

    /// <summary>A single persistent background thread used after <see cref="ResetRunnerThread"/> retires a thread
    /// whose <c>[ThreadStatic]</c> state was corrupted by a failing mutant.</summary>
    private sealed class NUnitRunnerThread
    {
        private readonly object gate = new();
        private Action? pending;
        private Exception? error;
        private bool done;
        private bool stop;

        public NUnitRunnerThread()
        {
            var thread = new Thread(Loop)
            {
                Name = "Mutato.NUnit.Runner",
                IsBackground = true,
            };
            thread.Start();
        }

        public void Invoke(Action work)
        {
            lock (gate)
            {
                pending = work;
                error = null;
                done = false;
                Monitor.Pulse(gate);
                while (!done)
                {
                    Monitor.Wait(gate);
                }

                if (error is { } ex)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
                }
            }
        }

        public void Retire()
        {
            lock (gate)
            {
                stop = true;
                Monitor.Pulse(gate);
            }
        }

        private void Loop()
        {
            while (true)
            {
                Action work;
                lock (gate)
                {
                    while (pending is null && !stop)
                    {
                        Monitor.Wait(gate);
                    }

                    if (stop)
                    {
                        return;
                    }

                    work = pending!;
                    pending = null;
                }

                Exception? caught = null;
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    caught = ex;
                }

                lock (gate)
                {
                    error = caught;
                    done = true;
                    Monitor.Pulse(gate);
                }
            }
        }
    }
}

/// <summary>
/// Direct binding to NUnit's <c>ITestAssemblyRunner</c> with dynamically emitted <c>ITestListener</c> and
/// <c>ITestFilter</c> proxies and compiled property accessors. Avoids XML filter building/parsing, XML progress event
/// serialization/parsing, and the discarded <c>ToXml(recursive: true)</c> result tree on every run. Cached per loaded
/// <c>nunit.framework</c> assembly; returns null when an unexpected NUnit shape is encountered so the host falls back
/// to <c>FrameworkController.RunTests</c>.
/// </summary>
internal sealed class DirectNUnitRunner
{
    private static readonly ConditionalWeakTable<Assembly, DirectBinding?> Cache = new();

    private readonly DirectBinding binding;
    private readonly object runner;
    private readonly Dictionary<string, string?> parentIdById;
    private readonly object reusableListener;
    private NUnitEvents? activeEvents;

    private DirectNUnitRunner(DirectBinding binding, object runner, Dictionary<string, string?> parentIdById)
    {
        this.binding = binding;
        this.runner = runner;
        this.parentIdById = parentIdById;
        reusableListener = binding.CreateListener(OnTestStarted, OnTestFinished);
    }

    public object EmptyFilter => binding.EmptyFilter;

    public static DirectNUnitRunner? TryBind(Assembly framework, Type controllerType, object controller)
    {
        var binding = Cache.GetValue(framework, DirectBinding.TryCreate);
        if (binding is null)
        {
            return null;
        }

        var runner = controllerType.GetProperty("Runner")?.GetValue(controller);
        if (runner is null || !binding.RunnerInterface.IsInstanceOfType(runner))
        {
            return null;
        }

        var loadedTest = binding.GetLoadedTest(runner);
        if (loadedTest is null)
        {
            return null;
        }

        var parents = new Dictionary<string, string?>(StringComparer.Ordinal);
        CollectParents(loadedTest, null, binding, parents);
        return new DirectNUnitRunner(binding, runner, parents);
    }

    private static void CollectParents(object test, string? parentId, DirectBinding b,
        Dictionary<string, string?> parents)
    {
        var id = b.TestId(test);
        if (id is not null)
        {
            parents[id] = parentId;
        }

        if (!b.TestIsSuite(test))
        {
            return;
        }

        if (b.TestChildren(test) is { } children)
        {
            foreach (var child in children)
            {
                if (child is not null)
                {
                    CollectParents(child, id, b, parents);
                }
            }
        }
    }

    /// <summary>Sets <c>Context.ExecutionStatus = StopRequested</c> directly on the runner so cooperative stops under
    /// <c>MainThreadWorkItemDispatcher</c> stop starting further tests without throwing <c>NotSupportedException</c>
    /// on every first-failure bail.</summary>
    public Action? CreateCooperativeStop()
    {
        var runnerType = runner.GetType();
        var ctxProp = runnerType.GetProperty("Context",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (ctxProp?.GetGetMethod(nonPublic: true) is not { } getCtxMethod)
        {
            return null;
        }

        var ctxType = ctxProp.PropertyType;
        var statusProp = ctxType.GetProperty("ExecutionStatus", BindingFlags.Instance | BindingFlags.Public);
        if (statusProp?.SetMethod is not { } setStatusMethod)
        {
            return null;
        }

        if (!Enum.TryParse(statusProp.PropertyType, "StopRequested", out var stopRequested))
        {
            return null;
        }

        var runnerParam = Expression.Parameter(typeof(object), "r");
        var ctxVar = Expression.Variable(ctxType, "ctx");
        var body = Expression.Block(
            [ctxVar],
            Expression.Assign(ctxVar, Expression.Call(Expression.Convert(runnerParam, runnerType), getCtxMethod)),
            Expression.IfThen(
                Expression.NotEqual(ctxVar, Expression.Constant(null, ctxType)),
                Expression.Call(ctxVar, setStatusMethod, Expression.Constant(stopRequested, statusProp.PropertyType))));
        var setter = Expression.Lambda<Action<object>>(body, runnerParam).Compile();
        return () =>
        {
            setter(runner);
            Interlocked.MemoryBarrier();
        };
    }

    /// <summary>Builds a direct <c>ITestFilter</c> for <paramref name="ids"/>: O(1) per leaf test with no ancestor
    /// walk, and O(1) per suite using the precomputed ancestor chain.</summary>
    public object FilterOf(IReadOnlyList<string> ids)
    {
        if (ids.Count == 1)
        {
            var singleId = ids[0];
            var ancestors = AncestorsOf(singleId);
            Func<string, bool, bool> match = (id, isSuite) =>
            {
                if (!isSuite)
                {
                    return string.Equals(id, singleId, StringComparison.Ordinal);
                }

                for (var i = 0; i < ancestors.Length; i++)
                {
                    if (string.Equals(ancestors[i], id, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }

                return false;
            };
            return binding.CreateFilter(match, match);
        }

        var idSet = new HashSet<string>(ids, StringComparer.Ordinal);
        var ancestorSet = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < ids.Count; i++)
        {
            var cur = ids[i];
            while (parentIdById.TryGetValue(cur, out var parent) && parent is not null && ancestorSet.Add(parent))
            {
                cur = parent;
            }
        }

        Func<string, bool, bool> multiMatch = (id, isSuite) =>
            isSuite ? ancestorSet.Contains(id) : idSet.Contains(id);
        return binding.CreateFilter(multiMatch, multiMatch);
    }

    private string[] AncestorsOf(string id)
    {
        var list = new List<string>(6);
        var cur = id;
        while (parentIdById.TryGetValue(cur, out var parent) && parent is not null)
        {
            list.Add(parent);
            cur = parent;
        }

        return list.ToArray();
    }

    public void Run(object filter, NUnitEvents events)
    {
        activeEvents = events;
        try
        {
            binding.Run(runner, reusableListener, filter);
        }
        finally
        {
            activeEvents = null;
        }
    }

    private void OnTestStarted(object test)
    {
        if (binding.TestIsSuite(test) || activeEvents is not { } ev)
        {
            return;
        }

        var id = binding.TestId(test);
        ev.OnStartedDirect(ev.FindCase(id) ?? FallbackCase(id, test));
    }

    private void OnTestFinished(object result)
    {
        if (activeEvents is not { } ev)
        {
            return;
        }

        var test = binding.ResultTest(result);
        if (binding.TestIsSuite(test))
        {
            return;
        }

        var id = binding.TestId(test);
        var status = binding.ResultStatus(result);
        var failed = status == binding.StatusFailed && binding.ResultLabel(result) != "Cancelled";
        var message = failed ? binding.ResultMessage(result) : null;
        ev.OnFinishedDirect(
            ev.FindCase(id) ?? FallbackCase(id, test),
            passed: status == binding.StatusPassed,
            failed,
            millis: binding.ResultDuration(result) * 1000.0,
            message);
    }

    private NUnitCase FallbackCase(string? id, object test) =>
        NUnitEvents.FallbackCase(id, binding.TestFullName(test), binding.TestName(test), binding.TestClassName(test));

    private sealed class DirectBinding
    {
        public Type RunnerInterface
        {
            get;
        }
        public object EmptyFilter
        {
            get;
        }
        public Action<object, object, object> Run
        {
            get;
        }
        public Func<object, object?> GetLoadedTest
        {
            get;
        }
        public Func<object, bool> TestIsSuite
        {
            get;
        }
        public Func<object, string?> TestId
        {
            get;
        }
        public Func<object, string?> TestName
        {
            get;
        }
        public Func<object, string?> TestFullName
        {
            get;
        }
        public Func<object, string?> TestClassName
        {
            get;
        }
        public Func<object, IEnumerable?> TestChildren
        {
            get;
        }
        public Func<object, object> ResultTest
        {
            get;
        }
        public Func<object, int> ResultStatus
        {
            get;
        }
        public Func<object, string?> ResultLabel
        {
            get;
        }
        public Func<object, double> ResultDuration
        {
            get;
        }
        public Func<object, string?> ResultMessage
        {
            get;
        }
        public int StatusPassed
        {
            get;
        }
        public int StatusFailed
        {
            get;
        }
        public Func<Action<object>, Action<object>, object> CreateListener
        {
            get;
        }
        public Func<Func<string, bool, bool>, Func<string, bool, bool>, object> CreateFilter
        {
            get;
        }

        private DirectBinding(
            Type runnerInterface,
            object emptyFilter,
            Action<object, object, object> run,
            Func<object, object?> getLoadedTest,
            Func<object, bool> testIsSuite,
            Func<object, string?> testId,
            Func<object, string?> testName,
            Func<object, string?> testFullName,
            Func<object, string?> testClassName,
            Func<object, IEnumerable?> testChildren,
            Func<object, object> resultTest,
            Func<object, int> resultStatus,
            Func<object, string?> resultLabel,
            Func<object, double> resultDuration,
            Func<object, string?> resultMessage,
            int statusPassed,
            int statusFailed,
            Func<Action<object>, Action<object>, object> createListener,
            Func<Func<string, bool, bool>, Func<string, bool, bool>, object> createFilter)
        {
            RunnerInterface = runnerInterface;
            EmptyFilter = emptyFilter;
            Run = run;
            GetLoadedTest = getLoadedTest;
            TestIsSuite = testIsSuite;
            TestId = testId;
            TestName = testName;
            TestFullName = testFullName;
            TestClassName = testClassName;
            TestChildren = testChildren;
            ResultTest = resultTest;
            ResultStatus = resultStatus;
            ResultLabel = resultLabel;
            ResultDuration = resultDuration;
            ResultMessage = resultMessage;
            StatusPassed = statusPassed;
            StatusFailed = statusFailed;
            CreateListener = createListener;
            CreateFilter = createFilter;
        }

        public static DirectBinding? TryCreate(Assembly framework)
        {
            try
            {
                var runnerIface = framework.GetType("NUnit.Framework.Api.ITestAssemblyRunner");
                var listenerIface = framework.GetType("NUnit.Framework.Interfaces.ITestListener");
                var filterIface = framework.GetType("NUnit.Framework.Interfaces.ITestFilter");
                var testIface = framework.GetType("NUnit.Framework.Interfaces.ITest");
                var resultIface = framework.GetType("NUnit.Framework.Interfaces.ITestResult");
                var resultStateType = framework.GetType("NUnit.Framework.Interfaces.ResultState");
                var testStatusType = framework.GetType("NUnit.Framework.Interfaces.TestStatus");
                var testFilterType = framework.GetType("NUnit.Framework.Internal.TestFilter");
                if (runnerIface is null || listenerIface is null || filterIface is null || testIface is null
                    || resultIface is null || resultStateType is null || testStatusType is null
                    || testFilterType is null)
                {
                    return null;
                }

                var emptyFilter = testFilterType.GetField("Empty", BindingFlags.Public | BindingFlags.Static)?.GetValue(
                    null);
                if (emptyFilter is null || !filterIface.IsInstanceOfType(emptyFilter))
                {
                    return null;
                }

                var runMethod = runnerIface.GetMethod("Run", [listenerIface, filterIface]);
                var loadedTestProp = runnerIface.GetProperty("LoadedTest");
                if (runMethod is null || loadedTestProp is null)
                {
                    return null;
                }

                if (!Enum.TryParse(testStatusType, "Passed", out var passedObj)
                    || !Enum.TryParse(testStatusType, "Failed", out var failedObj))
                {
                    return null;
                }

                var asmBuilder = AssemblyBuilder.DefineDynamicAssembly(
                    new AssemblyName("Mutato.NUnitDirect." + Guid.NewGuid().ToString("N")),
                    AssemblyBuilderAccess.Run);
                var modBuilder = asmBuilder.DefineDynamicModule("Main");

                var listenerCtor = EmitListener(modBuilder, listenerIface);
                var filterCtor = EmitFilter(modBuilder, filterIface, testIface);
                if (listenerCtor is null || filterCtor is null)
                {
                    return null;
                }

                var runParam = Expression.Parameter(typeof(object), "r");
                var listenerParam = Expression.Parameter(typeof(object), "l");
                var filterParam = Expression.Parameter(typeof(object), "f");
                var run = Expression.Lambda<Action<object, object, object>>(
                    Expression.Call(
                        Expression.Convert(runParam, runnerIface),
                        runMethod,
                        Expression.Convert(listenerParam, listenerIface),
                        Expression.Convert(filterParam, filterIface)),
                    runParam, listenerParam, filterParam).Compile();

                var getLoadedTest = CompileGetter<object?>(runnerIface, loadedTestProp);
                var testIsSuite = CompileGetter<bool>(testIface, testIface.GetProperty("IsSuite")!);
                var testId = CompileGetter<string?>(testIface, testIface.GetProperty("Id")!);
                var testName = CompileGetter<string?>(testIface, testIface.GetProperty("Name")!);
                var testFullName = CompileGetter<string?>(testIface, testIface.GetProperty("FullName")!);
                var testClassName = CompileGetter<string?>(testIface, testIface.GetProperty("ClassName")!);
                var testChildren = CompileGetter<IEnumerable?>(testIface, testIface.GetProperty("Tests")!);

                var resultTest = CompileGetter<object>(resultIface, resultIface.GetProperty("Test")!);
                var resultDuration = CompileGetter<double>(resultIface, resultIface.GetProperty("Duration")!);
                var resultMessage = CompileGetter<string?>(resultIface, resultIface.GetProperty("Message")!);

                var rsProp = resultIface.GetProperty("ResultState")!;
                var statusProp = resultStateType.GetProperty("Status")!;
                var labelProp = resultStateType.GetProperty("Label")!;
                var rParam = Expression.Parameter(typeof(object), "res");
                var rsExpr = Expression.Property(Expression.Convert(rParam, resultIface), rsProp);
                var resultStatus = Expression.Lambda<Func<object, int>>(
                    Expression.Convert(Expression.Property(rsExpr, statusProp), typeof(int)), rParam).Compile();
                var resultLabel = Expression.Lambda<Func<object, string?>>(
                    Expression.Property(rsExpr, labelProp), rParam).Compile();

                var onStartParam = Expression.Parameter(typeof(Action<object>), "s");
                var onFinishParam = Expression.Parameter(typeof(Action<object>), "f");
                var createListener = Expression.Lambda<Func<Action<object>, Action<object>, object>>(
                    Expression.New(listenerCtor, onStartParam, onFinishParam), onStartParam, onFinishParam).Compile();

                var passParam = Expression.Parameter(typeof(Func<string, bool, bool>), "p");
                var explicitParam = Expression.Parameter(typeof(Func<string, bool, bool>), "e");
                var createFilter = Expression.Lambda<Func<Func<string, bool, bool>, Func<string, bool, bool>, object>>(
                    Expression.New(filterCtor, passParam, explicitParam), passParam, explicitParam).Compile();

                return new DirectBinding(
                    runnerIface,
                    emptyFilter,
                    run,
                    getLoadedTest,
                    testIsSuite,
                    testId,
                    testName,
                    testFullName,
                    testClassName,
                    testChildren,
                    resultTest,
                    resultStatus,
                    resultLabel,
                    resultDuration,
                    resultMessage,
                    Convert.ToInt32(passedObj, CultureInfo.InvariantCulture),
                    Convert.ToInt32(failedObj, CultureInfo.InvariantCulture),
                    createListener,
                    createFilter);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static Func<object, T> CompileGetter<T>(Type iface, PropertyInfo prop)
        {
            var param = Expression.Parameter(typeof(object), "o");
            var access = Expression.Property(Expression.Convert(param, iface), prop);
            Expression body = typeof(T) == access.Type ? access : Expression.Convert(access, typeof(T));
            return Expression.Lambda<Func<object, T>>(body, param).Compile();
        }

        private static ConstructorInfo? EmitListener(ModuleBuilder mod, Type listenerIface)
        {
            var tb = mod.DefineType("DirectTestListener",
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
                typeof(object), [listenerIface]);
            var fStart = tb.DefineField(
                "_start",
                typeof(Action<object>),
                FieldAttributes.Private | FieldAttributes.InitOnly);
            var fFinish = tb.DefineField(
                "_finish",
                typeof(Action<object>),
                FieldAttributes.Private | FieldAttributes.InitOnly);

            var ctor = tb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard,
                [typeof(Action<object>), typeof(Action<object>)]);
            var cil = ctor.GetILGenerator();
            cil.Emit(OpCodes.Ldarg_0);
            cil.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
            cil.Emit(OpCodes.Ldarg_0);
            cil.Emit(OpCodes.Ldarg_1);
            cil.Emit(OpCodes.Stfld, fStart);
            cil.Emit(OpCodes.Ldarg_0);
            cil.Emit(OpCodes.Ldarg_2);
            cil.Emit(OpCodes.Stfld, fFinish);
            cil.Emit(OpCodes.Ret);

            var actionInvoke = typeof(Action<object>).GetMethod("Invoke")!;
            bool sawStart = false, sawFinish = false;
            foreach (var m in AllInterfaceMethods(listenerIface))
            {
                var pTypes = m.GetParameters().Select(p => p.ParameterType).ToArray();
                var mb = tb.DefineMethod(m.Name,
                    MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final
                    | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                    m.ReturnType, pTypes);
                var il = mb.GetILGenerator();
                if (m.Name == "TestStarted" && pTypes.Length == 1 && m.ReturnType == typeof(void))
                {
                    sawStart = true;
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fStart);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Callvirt, actionInvoke);
                    il.Emit(OpCodes.Ret);
                }
                else if (m.Name == "TestFinished" && pTypes.Length == 1 && m.ReturnType == typeof(void))
                {
                    sawFinish = true;
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fFinish);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Callvirt, actionInvoke);
                    il.Emit(OpCodes.Ret);
                }
                else if (m.ReturnType == typeof(void))
                {
                    il.Emit(OpCodes.Ret);
                }
                else
                {
                    return null;
                }

                tb.DefineMethodOverride(mb, m);
            }

            if (!sawStart || !sawFinish)
            {
                return null;
            }

            var built = tb.CreateType();
            return built?.GetConstructor([typeof(Action<object>), typeof(Action<object>)]);
        }

        private static ConstructorInfo? EmitFilter(ModuleBuilder mod, Type filterIface, Type testIface)
        {
            var idGetter = testIface.GetProperty("Id")?.GetMethod;
            var isSuiteGetter = testIface.GetProperty("IsSuite")?.GetMethod;
            if (idGetter is null || isSuiteGetter is null)
            {
                return null;
            }

            var tb = mod.DefineType("DirectTestFilter",
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
                typeof(object), [filterIface]);
            var fPass = tb.DefineField("_pass", typeof(Func<string, bool, bool>),
                FieldAttributes.Private | FieldAttributes.InitOnly);
            var fExplicit = tb.DefineField("_explicit", typeof(Func<string, bool, bool>),
                FieldAttributes.Private | FieldAttributes.InitOnly);

            var ctor = tb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard,
                [typeof(Func<string, bool, bool>), typeof(Func<string, bool, bool>)]);
            var cil = ctor.GetILGenerator();
            cil.Emit(OpCodes.Ldarg_0);
            cil.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
            cil.Emit(OpCodes.Ldarg_0);
            cil.Emit(OpCodes.Ldarg_1);
            cil.Emit(OpCodes.Stfld, fPass);
            cil.Emit(OpCodes.Ldarg_0);
            cil.Emit(OpCodes.Ldarg_2);
            cil.Emit(OpCodes.Stfld, fExplicit);
            cil.Emit(OpCodes.Ret);

            var funcInvoke = typeof(Func<string, bool, bool>).GetMethod("Invoke")!;
            bool sawPass = false, sawExplicit = false;
            foreach (var m in AllInterfaceMethods(filterIface))
            {
                var pTypes = m.GetParameters().Select(p => p.ParameterType).ToArray();
                var mb = tb.DefineMethod(m.Name,
                    MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final
                    | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                    m.ReturnType, pTypes);
                var il = mb.GetILGenerator();
                if (m.Name == "Pass" && pTypes.Length == 1 && pTypes[0] == testIface && m.ReturnType == typeof(bool))
                {
                    sawPass = true;
                    EmitTestMatch(il, fPass, idGetter, isSuiteGetter, funcInvoke);
                }
                else if (m.Name == "IsExplicitMatch" && pTypes.Length == 1 && pTypes[0] == testIface
                    && m.ReturnType == typeof(bool))
                {
                    sawExplicit = true;
                    EmitTestMatch(il, fExplicit, idGetter, isSuiteGetter, funcInvoke);
                }
                else if ((m.Name == "ToXml" || m.Name == "AddToXml") && !m.ReturnType.IsValueType)
                {
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Ret);
                }
                else
                {
                    return null;
                }

                tb.DefineMethodOverride(mb, m);
            }

            if (!sawPass || !sawExplicit)
            {
                return null;
            }

            var built = tb.CreateType();
            return built?.GetConstructor([typeof(Func<string, bool, bool>), typeof(Func<string, bool, bool>)]);
        }

        private static void EmitTestMatch(ILGenerator il, FieldBuilder funcField, MethodInfo idGetter,
            MethodInfo isSuiteGetter, MethodInfo funcInvoke)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, funcField);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, idGetter);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, isSuiteGetter);
            il.Emit(OpCodes.Callvirt, funcInvoke);
            il.Emit(OpCodes.Ret);
        }

        private static IEnumerable<MethodInfo> AllInterfaceMethods(Type iface)
        {
            var seen = new HashSet<MethodInfo>();
            foreach (var m in iface.GetMethods())
            {
                if (seen.Add(m))
                {
                    yield return m;
                }
            }

            foreach (var parent in iface.GetInterfaces())
            {
                foreach (var m in parent.GetMethods())
                {
                    if (seen.Add(m))
                    {
                        yield return m;
                    }
                }
            }
        }
    }
}

/// <summary>
/// Translates NUnit's progress events (delivered synchronously on the test's own thread, directly through
/// <see cref="DirectNUnitRunner"/> or as XML fragments through the <c>FrameworkController.RunTests</c> fallback)
/// into the shared <see cref="RunSink"/>, and keeps the current-test cell coverage reads. Outcomes map as
/// NUnit3TestAdapter maps them: passed and failed count, while skipped, ignored, inconclusive and warning
/// results are neither. A failure NUnit labels Cancelled is one this host's own stop caused, and is not
/// counted against the mutant either. Suite results are ignored, as the adapter ignores them: a failing
/// OneTimeSetUp already fails each of its tests, and the adapter only logs a failing OneTimeTearDown.
/// </summary>
internal sealed class NUnitEvents(NUnitSuite suite, RunSink sink)
{
    private static readonly XmlReaderSettings Fragment = new() { ConformanceLevel = ConformanceLevel.Fragment };

    private static string? currentUid;

    internal static Func<string?> CurrentUidResolver
    {
        get;
    } = () => Volatile.Read(ref currentUid);

    private static void SetCurrentUid(string? uid)
    {
        Volatile.Write(ref currentUid, uid);
        MutantContext.TestChanged(); // one id on every thread: each change is a test boundary
    }

    internal NUnitCase? FindCase(string? id) =>
        id is not null && suite.ById.TryGetValue(id, out var c) ? c : null;

    internal static NUnitCase FallbackCase(string? id, string? fullName, string? name, string? className) =>
        new(id ?? "", NUnitSuite.UidOf(fullName ?? name ?? id ?? "", 1), name ?? fullName ?? "", fullName ?? "",
            className);

    internal void OnStartedDirect(NUnitCase c)
    {
        SetCurrentUid(c.Uid);
        sink.CaseStarting(c.Uid, c.Name, c.ClassName);
    }

    internal void OnFinishedDirect(NUnitCase c, bool passed, bool failed, double millis, string? message)
    {
        SetCurrentUid(null);
        if (passed)
        {
            sink.Result(c.Uid, passed: true, millis, null);
        }
        else if (failed)
        {
            sink.Result(c.Uid, passed: false, millis,
                c.Name + " — " + (string.IsNullOrWhiteSpace(message) ? "(failure, details unavailable)" : message)
                    .ReplaceLineEndings(" ¶ "));
        }
        else
        {
            sink.NonVerdict(c.Uid, millis);
        }

        sink.CaseFinished(c.Uid);
    }

    public void OnEvent(string xml)
    {
        // NUnit swallows (and only traces) an exception thrown here, so nothing can escape anyway; a parse
        // failure must not lose the run's other results.
        try
        {
            if (xml.StartsWith("<start-test", StringComparison.Ordinal))
            {
                Started(xml);
            }
            else if (xml.StartsWith("<test-case", StringComparison.Ordinal))
            {
                Finished(xml);
            }
        }
        catch (XmlException) { }
    }

    private void Started(string xml)
    {
        using var r = XmlReader.Create(new StringReader(xml), Fragment);
        r.MoveToContent();
        var id = r.GetAttribute("id");
        OnStartedDirect(CaseOf(id, r.GetAttribute("fullname"), r.GetAttribute("name"), r.GetAttribute("classname")));
    }

    private void Finished(string xml)
    {
        using var r = XmlReader.Create(new StringReader(xml), Fragment);
        r.MoveToContent();
        var id = r.GetAttribute("id");
        var c = CaseOf(id, r.GetAttribute("fullname"), r.GetAttribute("name"), r.GetAttribute("classname"));
        var result = r.GetAttribute("result");
        var label = r.GetAttribute("label");
        var millis = double.TryParse(r.GetAttribute("duration"), NumberStyles.Float, CultureInfo.InvariantCulture,
            out var seconds)
            ? seconds * 1000.0
            : -1;
        string? message = null;
        var failed = result == "Failed" && label != "Cancelled";
        if (failed && !r.IsEmptyElement && r.ReadToDescendant("failure") && !r.IsEmptyElement
            && r.ReadToDescendant("message"))
        {
            message = r.ReadElementContentAsString();
        }

        OnFinishedDirect(c, passed: result == "Passed", failed, millis, message);
    }

    /// <summary>The explored case NUnit's id names. Exploration saw every case a filter can select, so the
    /// fallback (a case named from the event itself) is a guard, not a path.</summary>
    private NUnitCase CaseOf(string? id, string? fullName, string? name, string? className) =>
        FindCase(id) ?? FallbackCase(id, fullName, name, className);
}
