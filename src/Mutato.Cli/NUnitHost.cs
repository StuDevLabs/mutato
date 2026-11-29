using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using Mutato;

namespace Mutato.Cli;

/// <summary>
/// The in-process NUnit host (#663): drives the suite's own NUnit framework directly, through
/// <c>NUnit.Framework.Api.FrameworkController</c>, instead of through the VSTest adapter and NUnit's
/// engine. The adapter costs ~50–70 ms per run before a test starts (it builds an engine, a framework
/// controller and a fresh load of the suite each time); here the suite is loaded ONCE per worker and
/// each run is one <c>RunTests</c> call with an id filter, a few milliseconds for a handful of tests.
/// <para>
/// Version independence: <c>FrameworkController</c> is the XML API NUnit's own engine drives, and its
/// shape is the same from NUnit 3.14 to 5.x (5.0 only drops <c>StopRun</c>'s force flag). Every call
/// goes through corlib types (<see cref="Action{T}"/>, strings, an <see cref="System.Collections.IDictionary"/>
/// of settings), so mutato compiles against no NUnit at all and the suite's own copy loads in a
/// test-rooted context (<see cref="TestScopedLoadContext"/>). 3.14 is the floor because it is where an
/// <c>&lt;or&gt;</c> of ids became a hash lookup (NUnit's <c>InFilter</c>); before it, each id in the
/// filter walks the test tree, which makes a mutant covered by thousands of tests pay for it twice.
/// </para>
/// <para>
/// Settings follow what NUnit3TestAdapter passes, so tests see what <c>dotnet test</c> shows them: the
/// test directory as the work directory, synchronous events, the adapter's <c>{m}{a}</c> name pattern
/// (so display names, and the run history's killers, read the same), and no parallel workers. One
/// difference: a FIXED random seed, so that <c>[Random]</c> arguments, and the names built from them,
/// match in every worker of the run (the adapter keeps a seed file beside the tests for the same reason).
/// </para>
/// <para>
/// Synchronous events: NUnit reports a test starting and finishing on the thread that runs it, before
/// and after its body, so the current-test cell coverage reads is exact, as on the VSTest host (which
/// asks for the same thing). Tests run on NUnit's own runner thread, one at a time.
/// </para>
/// </summary>
internal sealed class NUnitHost : ITestHost
{
    private readonly NUnitSuite suite;

    private NUnitHost(NUnitSuite suite) => this.suite = suite;

    /// <summary>The oldest nunit.framework this host drives; older suites take the VSTest host.</summary>
    internal static readonly Version Floor = new(3, 14);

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

        if (suite.Cases.Count == 0)
        {
            // As the VSTest host: a 0-case baseline would score everything Survived, so die before READY
            // with the line WorkerPool.StartFailure turns into a plain message.
            Console.Error.WriteLine(
                $"NUnit host: [nunit.framework {suite.FrameworkVersion}] {VsTestHost.DiscoveredNoTests}{Path.GetFileName(testDll)}"
              + (selection is null ? "" : $" for {selection.Describe()}"));
            Environment.Exit(1);
        }

        MutantContext.CurrentTestResolver = NUnitEvents.CurrentUidResolver;
        return new NUnitHost(suite);
    }

    public int TestCount => suite.Cases.Count;
    public bool CanRecheck => true;
    public bool FailFastMayDropFailure => false; // the bail is sink-driven; the failure is recorded first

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
        // test starts, and the one running finishes. NUnit's StopRun(false) only sets flags (no wait on the run),
        // so it is safe from the failing test's own thread, where the bail fires. The deadline is poisoned first,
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
    public static async Task<int> RunCold(string testDll, TestSelection? selection)
    {
        ColdOneShot.Prepare();
        var suite = NUnitSuite.Load(testDll, selection);
        if (suite.Cases.Count == 0)
        {
            return ColdVerdict.DiscoveryEmpty;
        }

        return await ColdOneShot.RunAsync(
            uid => suite.ByUid.TryGetValue(uid, out var c) ? c.Name : null,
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

/// <summary>A suite loaded once through the framework's <c>FrameworkController</c>, by reflection.</summary>
internal sealed class NUnitSuite
{
    /// <summary>Any constant does: what matters is that every worker of a run gets the same one.</summary>
    internal const int RandomSeed = 1_663_663;

    private readonly Func<Action<string>, string, string> runTests;
    private readonly Action stopRun;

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
    public string AllFilter
    {
        get;
    }

    public Version? FrameworkVersion
    {
        get;
    }

    private NUnitSuite(Func<Action<string>, string, string> runTests, Action stopRun, List<NUnitCase> cases,
        string allFilter, Version? frameworkVersion)
    {
        this.runTests = runTests;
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
        var mutatoBin = Path.GetDirectoryName(typeof(NUnitSuite).Assembly.Location)!;
        try
        {
            // The suite's own NUnit, in a context rooted at the tests: mutato ships none, and whatever the suite
            // depends on binds its own copy rather than one mutato happens to deploy.
            var alc = new TestScopedLoadContext(testPath, mutatoBin);
            var testAsm = alc.LoadFromAssemblyPath(testPath);
            var framework = alc.LoadFromAssemblyName(new AssemblyName("nunit.framework"));
            var controllerType = framework.GetType("NUnit.Framework.Api.FrameworkController", throwOnError: true)!;
            var settings = new Dictionary<string, object>
            {
                ["NumberOfTestWorkers"] = 0,
                ["SynchronousEvents"] = true,
                ["WorkDirectory"] = testDir,
                ["RandomSeed"] = RandomSeed,
                ["DefaultTestNamePattern"] = "{m}{a}",
            };
            // A class selection reaches NUnit's own load as well, so a fixture outside it is never built: its
            // TestCaseSources aren't evaluated, however slow. Explore still decides which cases run; this only
            // narrows what is built, and NUnit keeps the SetUpFixtures above the classes it is given.
            if (selection is not null)
            {
                var loadNames = LoadNames(selection, TestSelection.CandidateClasses(testPath));
                if (loadNames.Count == 0)
                {
                    // Nothing selected. An empty LOAD would build every fixture (its sources too, however slow)
                    // only for Explore to drop them all, so the suite is empty without NUnit loading anything.
                    return new NUnitSuite(
                        (_, _) => "",
                        () =>
                        {
                        },
                        [],
                        FilterOf([]),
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
            var run = Bind<Func<Action<string>, string, string>>("RunTests", typeof(Action<string>), typeof(string));
            // NUnit 5 dropped the force flag: a stop is always cooperative there. Elsewhere it is false.
            Action stop = controllerType.GetMethod("StopRun", [typeof(bool)]) is { } withForce
                ? () => withForce.Invoke(controller, [false])
                : Bind<Action>("StopRun");

            load();
            var cases = Explore(explore("<filter/>"), selection);
            // No selection: an empty filter, which is what the suite's own runner applies.
            var all = selection is null ? "<filter/>" : FilterOf(cases.Select(c => c.Id));
            return new NUnitSuite(run, stop, cases, all, framework.GetName().Version);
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

    /// <summary>One run over <paramref name="filter"/>, on NUnit's runner thread; returns when it ends.</summary>
    public void Run(string filter, NUnitEvents events) => runTests(events.OnEvent, filter);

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
    public string? FilterFor(IReadOnlyList<string> uids)
    {
        var ids = new List<string>(uids.Count);
        foreach (var uid in uids)
        {
            if (ByUid.TryGetValue(uid, out var c))
            {
                ids.Add(c.Id);
            }
        }

        return ids.Count == 0 ? null : FilterOf(ids);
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
        // Per open suite: whether it is explicit, and the class of the fixture it is or sits in.
        var suites = new Stack<(bool Explicit, string? Fixture)>();
        using var r = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { IgnoreWhitespace = true });
        while (r.Read())
        {
            if (r.NodeType == XmlNodeType.EndElement && r.LocalName == "test-suite")
            {
                suites.Pop();
                continue;
            }

            if (r.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            var (underExplicit, fixture) = suites.Count > 0 ? suites.Peek() : (false, null);
            var isExplicit = underExplicit || r.GetAttribute("runstate") == "Explicit";
            if (r.LocalName == "test-suite")
            {
                if (!r.IsEmptyElement)
                {
                    suites.Push((isExplicit,
                        r.GetAttribute("type") == "TestFixture" ? r.GetAttribute("classname") ?? fixture : fixture));
                }

                continue;
            }

            if (r.LocalName != "test-case" || isExplicit)
            {
                continue;
            }

            var fullName = r.GetAttribute("fullname") ?? r.GetAttribute("name") ?? "";
            var className = fixture ?? r.GetAttribute("classname");
            var occurrence = seen[fullName] = seen.GetValueOrDefault(fullName) + 1;
            if (selection is not null && !selection.Matches(className))
            {
                continue;
            }

            cases.Add(new NUnitCase(
                r.GetAttribute("id") ?? "",
                UidOf(fullName, occurrence),
                r.GetAttribute("name") ?? fullName,
                fullName,
                className));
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
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 16);
    }
}

/// <summary>
/// Translates NUnit's progress events (XML fragments, delivered synchronously on the test's own thread)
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
        MutantContext.TestChanged(); // one id on every thread: each change is a test boundary (#562)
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
        var c = CaseOf(r.GetAttribute("id"), r.GetAttribute("fullname"), r.GetAttribute("name"),
            r.GetAttribute("classname"));
        SetCurrentUid(c.Uid);
        sink.CaseStarting(c.Uid, c.Name, c.ClassName);
    }

    private void Finished(string xml)
    {
        using var r = XmlReader.Create(new StringReader(xml), Fragment);
        r.MoveToContent();
        var c = CaseOf(r.GetAttribute("id"), r.GetAttribute("fullname"), r.GetAttribute("name"),
            r.GetAttribute("classname"));
        var result = r.GetAttribute("result");
        var label = r.GetAttribute("label");
        var millis = double.TryParse(r.GetAttribute("duration"), NumberStyles.Float, CultureInfo.InvariantCulture,
            out var seconds)
            ? seconds * 1000.0
            : -1;
        SetCurrentUid(null);
        if (result == "Passed")
        {
            sink.Result(c.Uid, passed: true, millis, null);
        }
        else if (result == "Failed" && label != "Cancelled")
        {
            string? message = null;
            if (!r.IsEmptyElement && r.ReadToDescendant("failure") && !r.IsEmptyElement
                && r.ReadToDescendant("message"))
            {
                message = r.ReadElementContentAsString();
            }

            sink.Result(c.Uid, passed: false, millis,
                c.Name + " — " + (string.IsNullOrEmpty(message) ? "(failure, details unavailable)" : message)
                    .ReplaceLineEndings(" ¶ "));
        }
        else
        {
            sink.NonVerdict(c.Uid, millis);
        }

        sink.CaseFinished(c.Uid);
    }

    /// <summary>The explored case NUnit's id names. Exploration saw every case a filter can select, so the
    /// fallback (a case named from the event itself) is a guard, not a path.</summary>
    private NUnitCase CaseOf(string? id, string? fullName, string? name, string? className) =>
        id is not null && suite.ById.TryGetValue(id, out var c)
            ? c
            : new NUnitCase(id ?? "", NUnitSuite.UidOf(fullName ?? name ?? id ?? "", 1), name ?? fullName ?? "",
                fullName ?? "", className);
}
