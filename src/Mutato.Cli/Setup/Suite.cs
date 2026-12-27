using System.Diagnostics;
using System.Reflection;
using Mutato.Cli.Build;
using Mutato.Cli.History;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Sweep;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Setup;

/// <summary>
/// One suite of a run (ADR 0002), as it stands once its build is in: its test assembly, the targets it reaches, the
/// host it runs on, its worker pool, and the ledger its verdicts are recorded into. What its coverage pass, its history
/// and its sweep learn is in <c>SuiteCoverage</c>, <c>SuiteHistory</c> and <c>SuiteSweep</c>.
/// </summary>
internal sealed class Suite : IDisposable
{
    public Suite(RunPlan plan, string tests, IdBases? idBases, IReadOnlyList<BuiltTarget> targets,
        IReadOnlyList<int> reach, string name = "", int index = 0, int count = 1)
    {
        Plan = plan;
        Tests = tests;
        TestDir = Path.GetDirectoryName(tests)!;
        IdBases = idBases;
        Targets = targets;
        Reach = reach;
        reached = [.. reach];
        Name = name;
        Index = index;
        Count = count;
    }

    /// <summary>The names a run gives its suites: each test project's name, or its path within the checkout where two
    /// share a name.</summary>
    public static IReadOnlyList<string> Names(IReadOnlyList<string> testsProjects)
    {
        var names = testsProjects.Select(p => Path.GetFileNameWithoutExtension(p)).ToList();
        return names.Select((n, i) => names.Count(o => string.Equals(o, n, StringComparison.OrdinalIgnoreCase)) > 1
            ? HistoryStore.SuiteId(testsProjects[i])
            : n).ToList();
    }

    /// <summary>The suite as the run's reports name it (<see cref="Names"/>).</summary>
    public string Name
    {
        get;
    }
    /// <summary>Its place in the run's order, which is the order the suites sweep in.</summary>
    public int Index
    {
        get;
    }
    /// <summary>How many suites the run has: with more than one, a type-initialization mutant goes to this suite's
    /// cold phase only if its coverage pass saw it run (ADR 0002).</summary>
    public int Count
    {
        get;
    }
    public bool Several => Count > 1;

    /// <summary>Why the test selection left this suite nothing to run, which takes it out of the run (ADR 0002);
    /// null for a suite that runs.</summary>
    public string? Skipped
    {
        get; private set;
    }
    /// <summary>The mutants an earlier suite killed, which this one doesn't run.</summary>
    public HashSet<int> KilledBefore
    {
        get; private set;
    } = [];

    /// <summary>The run's plan as this suite runs it: its own tests project, and the lanes its memory allows.</summary>
    public RunPlan Plan
    {
        get; private set;
    }
    public string Tests
    {
        get;
    }
    public string TestDir
    {
        get;
    }
    public MSTestConfiguration? MSTestSettings
    {
        get;
        private set;
    }
    public IdBases? IdBases
    {
        get;
    }
    public IReadOnlyList<BuiltTarget> Targets
    {
        get;
    }
    /// <summary>The targets this suite tests, by their place in <see cref="Targets"/>: those it reaches (ADR 0002), in
    /// the run's order. Every target, in a run with one suite.</summary>
    public IReadOnlyList<int> Reach
    {
        get;
    }
    private readonly HashSet<int> reached;

    /// <summary>This suite's verdicts, owned in one place: its phases record into it, the report snapshots it.
    /// </summary>
    public VerdictLedger Ledger
    {
        get;
    } = new();

    /// <summary>The fingerprint of the tests' output directory (<see cref="RecheckMemory.BuildFingerprint"/>),
    /// taken right after the build: before precompiling and before any worker starts, so nothing this run writes beside
    /// the tests is in it. Null when the run has no history or no recheck to remember.</summary>
    public ulong? BuiltFingerprint
    {
        get; init;
    }

    /// <summary>How many assemblies in the tests' output folder precompiling put native code in for this run
    /// (<see cref="Build.Precompile"/>): 0 when it was off.</summary>
    public int Precompiled
    {
        get; set;
    }

    /// <summary>Whether <paramref name="m"/> is a mutant of a target this suite reaches.</summary>
    public bool Reaches(Mutant m) => reached.Contains(BuiltTarget.IndexOf(Targets, m.Id));

    /// <summary>Whether this suite reaches target <paramref name="k"/> of the run.</summary>
    public bool Reaches(int k) => reached.Contains(k);

    /// <summary>The mutants of <paramref name="catalog"/> this suite tests: its targets'.</summary>
    public IReadOnlyList<Mutant> Mine(IReadOnlyList<Mutant> catalog) =>
        Reach.Count == Targets.Count ? catalog : catalog.Where(Reaches).ToList();

    /// <summary>Whether this suite has a say on <paramref name="m"/>: it reaches its target, and no earlier suite
    /// killed it.</summary>
    public bool Considers(Mutant m) => Reaches(m) && !KilledBefore.Contains(m.Id);

    /// <summary>Before the sweep: an earlier suite killed these, so this one doesn't run them (ADR 0002).</summary>
    public void PassOver(IReadOnlySet<int> killed) => KilledBefore = killed.ToHashSet();

    /// <summary>The mutants this suite killed, which no later suite runs.</summary>
    public IEnumerable<int> Kills(IReadOnlyList<Mutant> catalog) =>
        catalog.Where(m => Considers(m) && SuiteVerdicts.IsStandingKill(Ledger[m.Id])).Select(m => m.Id);

    /// <summary>The lanes memory holds this suite to.</summary>
    public void HoldLanes(int lanes) => Plan = Plan with { Workers = lanes };

    // ---- before the UI ----------------------------------------------------------------------------------------
    public string? Linked
    {
        get; private set;
    }
    public string EffHost
    {
        get; private set;
    } = "";
    public string? SnapshotRoot
    {
        get; private set;
    }
    public HashSet<string> SnapshotsBefore
    {
        get; private set;
    } = [];
    public Dictionary<string, (long Length, long WriteTicks)> VerifiedBefore
    {
        get; private set;
    } = new(StringComparer.Ordinal);
    public WorkerPool Pool
    {
        get; private set;
    } = null!;

    /// <summary>Before the UI exists: the target files the tests compile in, and the host the suite runs on.
    /// False, after saying why, when no host can run it.</summary>
    /// <param name="gated">The host a found suite's gate settled right after its build, which isn't asked
    /// twice.</param>
    public async Task<bool> SettleHostAsync(IReadOnlyList<Mutant> catalog, CancellationToken abort,
        string? gated = null)
    {
        // A target file the test project compiles into itself: a survivor there may be tested after all, and
        // only the run can say why. Said now, beside the build, and again in the report's trust banner.
        Linked = LinkedSources.Find(catalog, LinkedSources.DocumentsOf(Tests)) is { Count: > 0 } shared
            ? LinkedSources.Describe(shared, Path.GetFileName(Tests), Directory.GetCurrentDirectory())
            : null;
        if (Linked is not null)
        {
            SetupLog.Line($"  ! {Linked}");
        }

        var hostDecision = gated is not null ? new HostGate.HostDecision(gated)
            : HostGate.EvaluateDetailed(TestDir, Plan.Host, tests: Tests);
        if (hostDecision.Host is { } settled)
        {
            SetupLog.Default(SetupFact.Host, RunCards.Esc(settled));
            GuiSession.Current?.Phase("host", "done", settled);
        }
        if (hostDecision.Host is not { } effHost)
        {
            if (hostDecision.ServerProbeWorthwhile)
            {
                await ServerModeProbe.ReportAsync(Tests, TestDir, ServerModeProbe.Refusal.UnbindableHost, Plan.Time,
                    abort);
            }
            return false;
        }
        if (effHost == "mstest")
        {
            try
            {
                string? settings = null;
                if (Plan.TestsProject is { } project)
                {
                    var (tfm, _) = TfmPolicy.TestsTf(Plan.Bt.DetectTfms(project), Plan.Tf, Plan.TestsTf,
                        Path.GetFileName(project));
                    var configured = Plan.Bt.GetProp(project, tfm, "RunSettingsFilePath");
                    if (!string.IsNullOrWhiteSpace(configured))
                    {
                        settings = Path.GetFullPath(configured, Path.GetDirectoryName(project)!);
                    }
                }
                MSTestSettings = MSTestConfiguration.Prepare(Tests, settings, Plan.Selection);
                if (MSTestSettings.DroppedOptions.Count > 0)
                {
                    SetupLog.Line($"  ! MSTest settings: not applying {string.Join(", ", MSTestSettings.DroppedOptions)} "
                        + "from testconfig.json: mutato runs MSTest without the app's reporting, coverage, dump or "
                        + "retry extensions.");
                }
                if (MSTestSettings.MinimumExpectedTests is { } minimum && Plan.Selection is not null)
                {
                    SetupLog.Line($"  ! MSTest settings: minimum-expected-tests {minimum} not checked: the test-class "
                        + "selection runs part of the suite.");
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException
                or FormatException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
            {
                SetupLog.Refuse($"Cannot load MSTest settings for {Path.GetFileName(Tests)}: {e.Message}");
                return false;
            }
        }

        // No runtime to deploy, and no copy-count to police: the runtime (MutantContext) is
        // injected into the instrumented target, and every OTHER copy of it — the hooks'
        // Mutato.Runtime.dll beside the tests, the host's own — aliases the same corlib state
        // cells (see MutantContext's class doc). Nothing needs copying, patching, deleting, or
        // redirecting. The cold .cctor subprocess unifies through the same cells, seeded from
        // the MUTANT_ACTIVE_ID env var by whichever copy loads first.
        EffHost = effHost;
        return true;
    }

    /// <summary>Before anything runs, so a run's leftovers can be told from files the user already had.</summary>
    public void TakeSnapshots()
    {
        SnapshotRoot = Path.GetDirectoryName(Plan.TestsProject);
        SnapshotsBefore = SnapshotFiles.Present(SnapshotRoot);
        VerifiedBefore = SnapshotFiles.VerifiedStamps(SnapshotRoot);
    }

    /// <summary>A selection the bare cold exec can't spell would let the tests it leaves out decide cold verdicts:
    /// refused before the baseline spends anything.</summary>
    public string? SelectionProblem() => ColdSelectionProblem(Plan.Selection, EffHost, Tests, TestDir);

    /// <summary>Why the bare cold exec can't run exactly this selection, or null when it can (or the host's cold runs
    /// don't take a bare exec): a runner mutato can't spell a filter for would run every test, and TUnit's tree filter
    /// can't tell two classes of one name apart in some namespace layouts.</summary>
    private static string? ColdSelectionProblem(TestSelection? selection, string effHost, string tests, string testDir)
    {
        if (selection is null || TestHostRegistry.Info(effHost).ColdViaWorker)
        {
            return null;
        }

        if (!TestHostRegistry.ColdExecCanFilter(testDir))
        {
            return $"{selection.Describe()}: the cold runs on the {effHost} host would run every test, since mutato can't "
                + "tell this suite's runner which classes to run (it knows xUnit v3 and TUnit). Run without a test selection, or "
                + "pick another --host.";
        }

        try
        {
            _ = TestHostRegistry.ColdExecFilterArgs(testDir, selection, TestCandidates.Of(tests));
            return null;
        }
        catch (InvalidOperationException e)
        {
            return e.Message + ".";
        }
    }

    /// <summary>Before its coverage pass, in a run with several suites and a test selection: a suite with no class
    /// the selection matches has nothing to run, and is passed by (ADR 0002). One whose matching classes hold no test
    /// is found by its pass.</summary>
    public bool SkipIfUnselected(RunUi ui)
    {
        if (Unselected() is not { } why)
        {
            return false;
        }

        Skip(ui, why);
        return true;
    }

    /// <summary>Why this suite takes no part in the run, read from its assembly before anything about it is checked
    /// (its host, its cold runner's filter): a run with several suites whose selection matches no class in it. Null
    /// when it takes part.</summary>
    public string? Unselected() => UnselectedIn(Plan.Selection, Several, Tests);

    /// <inheritdoc cref="Unselected"/>
    public static string? UnselectedIn(TestSelection? selection, bool several, string tests)
    {
        if (!several || selection is null)
        {
            return null;
        }

        try
        {
            return TestSelection.CandidateClasses(tests).Any(selection.Matches)
                ? null
                : $"{selection.Describe()} matches no class in it";
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The test methods in a suite's test assembly; none when it can't be read.</summary>
    public static IReadOnlyCollection<TestMethod> TestMethods(string tests)
    {
        try
        {
            return TestCandidates.Of(tests).Methods;
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>What to say of each <c>--exclude-test</c> pattern that names no test method in any of the suites, and
    /// each <c>--exclude-test-category</c> none of them mentions. Nothing when a suite can't be read.</summary>
    public static IReadOnlyList<string> UnmatchedExclusions(TestSelection selection, IReadOnlyList<string> tests)
    {
        try
        {
            var methods = selection.ExcludeTests.Count == 0
                ? []
                : tests.SelectMany(t => TestCandidates.Of(t).Methods).ToHashSet();
            return
            [
                .. selection.UnmatchedTests(methods).Select(p =>
                    $"--exclude-test {p} matches no test, so it leaves nothing out: a pattern is a test's class and method "
                    + "(ParserTests.Reads_a_date, or with the namespace) or, with no dot, its method's name, * for any run "
                    + "of characters; it can't name one row of a test"),
                .. selection.ExcludeCategories.Where(c => !tests.Any(t => TestCandidates.Mentions(t, c))).Select(c =>
                    $"--exclude-test-category {c}: nothing in the tests' own assembly names it, so it probably leaves "
                    + "nothing out; check the spelling"),
            ];
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The classes in a suite's test assembly that could hold tests (<see cref="TestSelection.CandidateClasses"/>);
    /// none when it can't be read.</summary>
    public static IReadOnlyList<string> Classes(string tests)
    {
        try
        {
            return TestSelection.CandidateClasses(tests);
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>This suite takes no further part in the run, which says why.</summary>
    public void Skip(RunUi ui, string why)
    {
        Skipped = why;
        ui.Note($"  suite     : {Name} skipped — {why}");
    }

    /// <summary>Warm/coverage workers run out-of-process, inside the suite's own app (`dotnet exec tests.dll` with
    /// mutato's agent as a startup hook); WorkerPool owns the spawn recipe and hands back a Worker to talk to each
    /// one over stdio.</summary>
    public void OpenPool(Activity? run, RunUi ui)
    {
        Pool = new WorkerPool(
            Tests,
            Assembly.GetEntryAssembly()!.Location,
            Plan.Host,
            Plan.Selection,
            Plan.Time,
            EffHost,
            IdBases,
            MSTestSettings);
        Pool.TraceRun = run;
        // A worker that keeps failing to bind one assembly name says so, unprompted, and the
        // run says it once. Loud on FIRST fire only — the same rule the recycle warning follows
        // below; the summary note and the trust banner carry the totals. Report only: this never
        // recycles anything and never moves a budget.
        Pool.OnFirstRecurringBind = b => ui.Note(
            $"  ! a warm worker has asked for {b.Assembly} at least {b.Count:N0} times and never got it. Nothing caches a "
            + "failed bind, so every reflection touch re-fails and the runtime pins an exception per attempt — "
            + "the shape that slows reruns down. Usually a version skew; the version above is the one asked for.");
    }

    /// <summary>What the coverage pass saw the suite write into its output folder, and how the run keeps its
    /// processes apart for it; null when it wrote nothing there.</summary>
    public string? FolderWritesLine() =>
        Pool.Folder.Writes is not { } writes ? null
            : Pool.Folder.Copies
                ? $"  folder    : the tests write into their output folder ({writes.Describe()}) → every worker runs in "
                    + "a copy of its own"
                : $"  ! folder  : the tests write into their output folder ({writes.Describe()}), and the {EffHost} host "
                    + "runs every process there: what one leaves can fail another's tests, and score a mutant Killed "
                    + "for it";

    /// <summary>The first copy of the tests' folder that couldn't be made; null while every one has been.
    /// </summary>
    public string? CopyFailureLine() =>
        Pool.Folder.CopyFailure is { } copyFailure
            ? $"  ! folder  : a copy of the tests' output folder couldn't be made ({copyFailure}); a process without "
                + "one ran in the build output itself"
            : null;

    /// <summary>Whether <paramref name="t"/> was compiled with /optimize+: only csc-mutato acts on the switch.</summary>
    public bool Optimized(BuiltTarget t) =>
        Plan.Optimize && InstrumentationRequest.FrontEndFor(t.Project) == InstrumentationFrontEnd.Csc;

    /// <summary>Whether a target this suite reaches was compiled optimized: what makes <c>--no-optimize</c> worth
    /// naming when its baseline is red. An F#-only suite's isn't, whatever the run's other suites test.</summary>
    public bool ReachesOptimized => Reach.Any(k => Optimized(Targets[k]));

    public void Dispose() => Pool?.Dispose();
}
