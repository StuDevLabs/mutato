using Mutato.Cli.Build;
using Mutato.Cli.Coverage;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Setup;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.History;

/// <summary>What is left to run of a survivor's covering tests, once the ones it already survived are taken out
/// (<see cref="SuiteHistory.LeftToRun"/>).</summary>
/// <param name="Tests">The uids of the covering tests that are new or changed since it survived.</param>
/// <param name="Covering">How many tests cover it.</param>
/// <param name="MayNarrow">Whether running only <paramref name="Tests"/> decides it as running them all would.</param>
internal readonly record struct SurvivorTests(string[] Tests, int Covering, bool MayNarrow);

/// <summary>
/// One suite's view of the run history (ADR 0002): the setup its records go under, what earlier runs left for its
/// mutants, and what decides each of them, by which a verdict is reused or recorded. <see cref="Prepare"/> runs before
/// the baseline, <see cref="ReadAsync"/> once the coverage pass is in, and <see cref="Routed"/> once its mutants are routed.
/// </summary>
internal sealed class SuiteHistory(Suite suite)
{
    // A cold mutant is decided by the whole suite, which the suite fingerprint already checks. Its covering tests
    // are whichever touched a static constructor first, which moves from run to run, so they don't key it.
    private static readonly string[] ColdCovering = [CoverageMap.Sentinel + "\0cold"];

    // Test code that can't be read matches nothing, so nothing is reused.
    private readonly string unreadable = Guid.NewGuid().ToString("N");
    private TestCodeFingerprint?[]? testCodes;
    private Task<OpenedTestCode?[]>? openTestCodesTask;
    private Task<(TestCodeFingerprint?[] Codes, uint[] SuiteNames, HashedTestCode? FirstHashed)>? finishTestCodesTask;
    private HashedTestCode? pendingTestCodeNote;
    private bool testCodesApplied;
    private uint[] suiteNamesOf = [];
    private readonly Dictionary<(int Target, string Uid), ulong?> testKeys = [];
    // Tests another test shares its class and name with: which of them ran before can't be told.
    private HashSet<string> sharedNames = [];
    private CoverageData coverage = null!;
    private SuiteRoutes routes = SuiteRoutes.None();

    // ---- the history's setup ----------------------------------------------------------------------------------
    /// <summary>Each target's setup (ADR 0002): the framework its own assembly was built for, as a run of it alone
    /// names it; the suite, the configuration and the selection are this suite's.</summary>
    public string[] Setups
    {
        get; private set;
    } = [];
    /// <summary>The suite-wide records (the second unmutated pass, the memory measured) go by the setup of the first
    /// target it reaches, optimized when any target it reaches is.</summary>
    public string HistorySetup
    {
        get; private set;
    } = "";
    public ulong? TestBuild
    {
        get; private set;
    }
    private RunHistory? historyFile;

    // ---- what the history holds for this suite's mutants -------------------------------------------------------
    public LoadedHistory? Loaded
    {
        get; private set;
    }
    public Dictionary<int, string[]> KnownKillers
    {
        get; private set;
    } = new();
    /// <summary>The host the history records this suite's verdicts under: the one its workers really ran.</summary>
    public string Host
    {
        get; private set;
    } = "";
    public uint[] SuiteNamesOf
    {
        get
        {
            EnsureTestCodesReady();
            return suiteNamesOf;
        }
        private set => suiteNamesOf = value;
    }
    /// <summary>The mutants an earlier run marked first-touch, whose mark still holds.</summary>
    public HashSet<int> MarkedFirstTouch
    {
        get; private set;
    } = [];
    /// <summary>The first-touch mutants of the history's answer for the second unmutated pass, by this run's ids;
    /// null when no answer was taken.</summary>
    public IReadOnlySet<int>? RememberedFirstTouch
    {
        get; private set;
    }

    /// <summary>This suite's setups, and what the second unmutated pass can take from the run history.
    /// <paramref name="historyFile"/> is the history as the run read it at the start.</summary>
    public void Prepare(RunHistory? historyFile)
    {
        var plan = suite.Plan;
        var suiteId = plan.TestsProject is { } setupProject
            ? HistoryStore.SuiteId(setupProject)
            : Path.GetFileName(suite.Tests);

        var runnerSettings = RunHistory.RunnerSettingsOf(suite.Tests, suite.MSTestSettings?.SourceRunSettings);
        if (suite.MSTestSettings?.InlineSettingsHash is { } hash)
        {
            runnerSettings += ":" + hash;
        }
        // A suite the selection leaves nothing in opens no pool, and takes no part in the history.
        var runtime = suite.Pool?.RuntimeSetup ?? "";

        string Setup(BuiltTarget t, bool optimized) => RunHistory.SetupOf(
            suiteId,
            RunHistory.TargetFrameworkOf(Path.Combine(suite.TestDir, t.TargetFileName)),
            plan.Bt.Configuration,
            plan.Selection,
            optimized,
            runnerSettings,
            runtime,
            RunHistory.Platform,
            plan.Bt.BuildPropertiesKey);

        Setups = suite.Targets.Select(t => Setup(t, suite.Optimized(t))).ToArray();
        // The suite-wide records describe every target it reaches, so they are optimized when any of those is: a
        // suite that reaches an F# target first and a C# one after must not read the memory measured unoptimized.
        HistorySetup = Setup(suite.Targets[suite.Reach[0]], suite.ReachesOptimized);

        TestBuild = historyFile is not null && plan.Recheck != RecheckMode.Off ? suite.BuiltFingerprint : null;
        this.historyFile = historyFile;
        // Indexing the test assemblies depends only on the built DLLs, so starting it here lets it overlap the
        // coverage pass instead of stalling between coverage and the warm sweep.
        if (historyFile is not null && suite.Skipped is null
            && (plan.HistoryPaths?[suite.Reach[0]] ?? plan.HistoryPath) is not null)
        {
            var testsProjectDir = plan.TestsProject is { } tp
                ? Path.GetDirectoryName(Path.GetFullPath(tp))
                : null;
            openTestCodesTask = Task.Run(() => OpenAllTestCodes(suite.Tests, suite.Targets, suite.Reach,
                testsProjectDir, plan.Time));
        }
    }

    private static OpenedTestCode?[] OpenAllTestCodes(string tests, IReadOnlyList<BuiltTarget> targets,
        IReadOnlyList<int> reach, string? testsProjectDir, TimeProvider time)
    {
        var opened = new OpenedTestCode?[targets.Count];
        foreach (var k in reach)
        {
            opened[k] = HistoryReuse.OpenTestCode(tests, [targets[k].TargetFileName], testsProjectDir, time);
        }
        return opened;
    }

    /// <summary>The second unmutated pass's answer the history holds for this build, by host; null when the run takes
    /// none. Only the default recheck takes the history's answer: --recheck asks for the pass itself. The files are read
    /// again when the answer would be taken, every reached target's as at the start (the suite's records are in
    /// those), so a failed pass another run saved since the start still counts.</summary>
    /// <param name="mutants">The mutants a run of part of the target scores: an answer for just those will do too.
    /// </param>
    public Func<string?, RecheckRecord?>? RememberedRecheck(IReadOnlySet<int>? mutants)
    {
        var plan = suite.Plan;
        if (TestBuild is not { } build || historyFile is not { } atStart || plan.Reuse == ReuseMode.None
            || plan.Recheck != RecheckMode.Auto || plan.HistoryPaths is not { } historyPaths)
        {
            return null;
        }
        var paths = suite.Reach.Select(k => historyPaths[k]).ToList();
        return host =>
        {
            RecheckRecord? Taken(RunHistory h) => RecheckMemory.Skippable(h, build, VerdictEpoch.Engine,
                host ?? suite.EffHost, HistorySetup, RunHistory.Today(plan.Time), mutants);

            return Taken(atStart) is null
                ? null
                : Taken(RunHistory.Union(paths.Select(p => RunHistory.Load(p, TextWriter.Null)).ToList()));
        };
    }

    /// <summary>Once the coverage pass is in: what earlier runs learned about each of this suite's mutants, read
    /// before routing, whose first-touch scan takes the marks earlier runs left. When the history has no entries yet,
    /// finishing the test-code hashes stays in the background until observation at the end of the run.</summary>
    public async Task ReadAsync(BaselineOutcome baseline, CoverageData coverage, IReadOnlyList<Mutant> catalog,
        RunHistory? historyFile, Dictionary<int, ulong>? historyKeys, RunUi ui)
    {
        this.coverage = coverage;
        var plan = suite.Plan;
        // Named by the file of the first target this suite reaches.
        Loaded = (plan.HistoryPaths?[suite.Reach[0]] ?? plan.HistoryPath) is { } historyPath && historyFile is not null
            && historyKeys is not null
            ? HistoryReuse.Load(historyPath, historyFile, historyKeys, plan, catalog, coverage, ui)
            : null;
        var history = Loaded;
        KnownKillers = history?.KnownKillers ?? new Dictionary<int, string[]>();

        // What decides each covered mutant, for the history to record and for reuse to compare: its route, and its
        // covering tests by name and by their code.
        Host = baseline.WorkerHost ?? suite.EffHost;
        sharedNames = TestSet.SharedNames(coverage.CaseMs.Keys.Concat(coverage.Names.Uids), coverage.Classes,
            coverage.Names);

        // The history's answer names mutants by key; this run's ids for them.
        if (baseline.RememberedRecheck is { } remembered && historyKeys is not null)
        {
            var keyed = remembered.FirstTouch.ToHashSet();
            RememberedFirstTouch = historyKeys
                .Where(kv => keyed.Contains(kv.Value))
                .Select(kv => kv.Key)
                .ToHashSet();
        }

        if (history is null)
        {
            testCodes = null;
            testCodesApplied = true;
            SuiteNamesOf = ComputeSuiteNames(coverage, null);
            MarkedFirstTouch = new HashSet<int>();
            return;
        }

        // One per target: a target's own code is left out of what its tests reach, since its mutants are keyed by
        // their own member, but every other target's is in, so an edit to one target re-runs the reused verdicts of
        // another whose tests reach it, as a run of that other target alone would.
        // Only the targets this suite reaches: it has no mutant of another.
        var openedTask = openTestCodesTask ?? Task.Run(() => OpenAllTestCodes(suite.Tests, suite.Targets, suite.Reach,
            plan.TestsProject is { } tp ? Path.GetDirectoryName(Path.GetFullPath(tp)) : null, plan.Time));
        finishTestCodesTask = Task.Run(async () =>
        {
            var opened = await openedTask.ConfigureAwait(false);
            var codes = new TestCodeFingerprint?[suite.Targets.Count];
            HashedTestCode? firstHashed = null;
            foreach (var k in suite.Reach)
            {
                var hashed = HistoryReuse.HashTestNames(opened[k]!, coverage, plan.Time);
                codes[k] = hashed.Code;
                if (k == suite.Reach[0])
                {
                    firstHashed = hashed;
                }
            }
            return (codes, ComputeSuiteNames(coverage, codes), firstHashed);
        });

        // With no prior entries, routing and the sweep never read testCodes or SuiteNamesOf; letting the hashing
        // finish alongside the sweep keeps it off the critical path.
        if (history.File.Entries.Count == 0)
        {
            MarkedFirstTouch = new HashSet<int>();
            return;
        }

        await EnsureTestCodesAsync(ui);
        MarkedFirstTouch = catalog.Where(m => history.Keys.TryGetValue(m.Id, out var key)
                && history.File.Entries.TryGetValue(key, out var e)
                && RunHistory.MarkedFirstTouch(e, FirstTouchKeyOf(m), Host, SetupOf(m)))
            .Select(m => m.Id).ToHashSet();
    }

    /// <summary>Awaits background test-code hashing if it was deferred past <see cref="ReadAsync"/>, and posts its note
    /// to <paramref name="ui"/>.</summary>
    public async Task EnsureTestCodesAsync(RunUi? ui)
    {
        if (finishTestCodesTask is null)
        {
            return;
        }
        TimeSpan wait = TimeSpan.Zero;
        if (!testCodesApplied)
        {
            var waitBegan = suite.Plan.Time.GetTimestamp();
            var (codes, suiteNames, firstHashed) = await finishTestCodesTask;
            wait = suite.Plan.Time.GetElapsedTime(waitBegan);
            testCodes = codes;
            suiteNamesOf = suiteNames;
            pendingTestCodeNote = firstHashed;
            testCodesApplied = true;
        }
        if (pendingTestCodeNote is { } note)
        {
            pendingTestCodeNote = null;
            HistoryReuse.NoteTestCode(note, ui, wait);
        }
    }

    private void EnsureTestCodesReady()
    {
        if (testCodesApplied || finishTestCodesTask is null)
        {
            return;
        }
        var (codes, suiteNames, firstHashed) = finishTestCodesTask.GetAwaiter().GetResult();
        testCodes = codes;
        suiteNamesOf = suiteNames;
        pendingTestCodeNote = firstHashed;
        testCodesApplied = true;
    }

    private uint[] ComputeSuiteNames(CoverageData cov, TestCodeFingerprint?[]? codes)
    {
        var names = cov.CaseMs.Keys.Concat(cov.Names.Uids).Distinct().Select(cov.Names.NameOf).ToArray();
        return suite.Targets.Select((_, k) =>
            RunHistory.Fingerprint(names.Append(CoverageMap.Sentinel + "\0" + (codes?[k]?.All ?? unreadable))))
            .ToArray();
    }

    /// <summary>Once its mutants are routed: a covered mutant's key takes its route.</summary>
    public void Routed(SuiteRoutes routes) => this.routes = routes;

    public string SetupOf(Mutant m) => Setups[BuiltTarget.IndexOf(suite.Targets, m.Id)];

    private string AllCodeOf(int k)
    {
        EnsureTestCodesReady();
        return testCodes?[k]?.All ?? unreadable;
    }

    private string CodeOf(int k, string name)
    {
        EnsureTestCodesReady();
        return testCodes?[k]?.Of(name) ?? unreadable;
    }

    public uint SuiteOf(Mutant m)
    {
        EnsureTestCodesReady();
        return SuiteNamesOf[BuiltTarget.IndexOf(suite.Targets, m.Id)];
    }

    /// <summary>The mutants an earlier run's pass found first-touch only, under the same member and suite.
    /// </summary>
    public uint FirstTouchKeyOf(Mutant m) => RunHistory.FirstTouchKey(SuiteOf(m), m.MemberHash);

    /// <summary>The first-touch mark this run gives a mutant: its pass, or an earlier run's mark that still holds,
    /// found it.</summary>
    public uint? FirstTouchMarkOf(Mutant m) => routes.FirstTouch.AllFirstTouch.Contains(m.Id)
        || MarkedFirstTouch.Contains(m.Id)
        ? FirstTouchKeyOf(m)
        : null;

    /// <summary>What decides a covered mutant, for the history to record and for reuse to compare: its route, and its
    /// covering tests by name and by their code. Either way, the mutant's own member is part of what decided it
    /// (RunHistory.Covering).</summary>
    public uint CoveringOf(Mutant m)
    {
        var k = BuiltTarget.IndexOf(suite.Targets, m.Id);
        return RunHistory.Covering(routes.RouteOf.GetValueOrDefault(m.Id) == HistoryRoute.Cold
            ? ColdCovering
            : (coverage.Map.GetValueOrDefault(m.Id) ?? [])
                .Select(u => u == CoverageMap.Sentinel
                    ? u + "\0" + AllCodeOf(k)
                    : coverage.Names.NameOf(u) + "\0" + CodeOf(k, coverage.Names.NameOf(u))), m.MemberHash);
    }

    /// <summary>The covering tests a survivor of this suite has survived, for the history to record and a later run to
    /// compare one by one, less any whose name another test shares. Null for a mutant any test can reach, and for a
    /// first-touch one, whose covering tests are whichever filled the cache first.</summary>
    public TestSet? TestsOf(Mutant m) => ComparesTests(m)
        ? TestSet.Of(CoveringUids(m).Select(u => TestKeyOf(m, u)).OfType<ulong>())
        : null;

    /// <summary>The covering tests <paramref name="m"/> hasn't survived yet: those whose name or code isn't among the
    /// ones <paramref name="e"/> records, and those that share a name with another test. Null when the history's survivor
    /// can't be compared test by test (<see cref="RunHistory.CanCompareTests"/>), or another suite decides the mutant too
    /// (<paramref name="decision"/> is every suite's as one), so its whole key decides.</summary>
    public SurvivorTests? LeftToRun(Mutant m, HistoryEntry e, SuiteDecision decision)
    {
        if (!ComparesTests(m) || !RunHistory.CanCompareTests(e, RunHistory.MemberKey(m.MemberHash), decision.Route,
                decision.Host, SetupOf(m), decision.Setups))
        {
            return null;
        }

        var uids = CoveringUids(m);
        return new SurvivorTests(
            e.Tests!.Missing(uids, u => TestKeyOf(m, u)),
            uids.Length,
            // Off its test's flow, a hit is credited to whichever test was running, so the tests only decide together. And
            // tests that fail when the suite runs twice lean on what ran before them, which leaving some out changes.
            !coverage.OffFlow.ContainsKey(m.Id) && routes.FirstTouch.Answer != RecheckAnswer.Failed);
    }

    private bool ComparesTests(Mutant m) =>
        routes.RouteOf.GetValueOrDefault(m.Id) == HistoryRoute.Warm && FirstTouchMarkOf(m) is null;

    private string[] CoveringUids(Mutant m) => coverage.Map.GetValueOrDefault(m.Id) ?? [];

    // Null for a test that shares its class and name with another.
    private ulong? TestKeyOf(Mutant m, string uid)
    {
        var k = BuiltTarget.IndexOf(suite.Targets, m.Id);
        if (!testKeys.TryGetValue((k, uid), out var key))
        {
            var name = coverage.Names.NameOf(uid);
            testKeys[(k, uid)] = key = sharedNames.Contains(uid)
                ? null
                : TestSet.KeyOf(coverage.Classes.GetValueOrDefault(uid) ?? "", name, CodeOf(k, name));
        }
        return key;
    }

    /// <summary>How this suite decides a mutant, as the run history keys it.</summary>
    public SuiteDecision DecisionOf(Mutant m) =>
        new(CoveringOf(m), routes.RouteOf.GetValueOrDefault(m.Id), SuiteOf(m), SetupOf(m), Host);

    /// <summary>A warm mutant's covering key had it gone cold: a first-touch mutant left warm past the reroute
    /// budget is matched on its first-touch mark, since its covering tests move between runs.</summary>
    public static uint ColdCoveringOf(Mutant m) => RunHistory.Covering(ColdCovering, m.MemberHash);

    /// <summary>What the history records of the run this suite's verdicts came from: target <paramref name="k"/>'s
    /// suite fingerprint and setup.</summary>
    public HistorySource SourceFor(int k)
    {
        EnsureTestCodesReady();
        return new(Loaded!.Commit, VerdictEpoch.Engine, Host, SuiteNamesOf[k], suite.Plan.TimeoutSec, Setups[k]);
    }

    /// <summary>What the history records of the run this suite's verdict on <paramref name="m"/> came from: its
    /// target's source.</summary>
    public HistorySource SourceOf(Mutant m) => SourceFor(BuiltTarget.IndexOf(suite.Targets, m.Id));

    // ---- what the sweep takes from earlier runs --------------------------------------------------------------
    /// <summary>Warm kills the history already saw on the same test, under the same code and tests.</summary>
    public HashSet<int> KillsSeenBefore(IEnumerable<Mutant> warmCovered) =>
        Loaded is { } history && suite.Plan.Reuse != ReuseMode.None
            ? warmCovered.Where(m => history.Keys.TryGetValue(m.Id, out var key)
                    && history.File.Entries.TryGetValue(key, out var e) && !history.File.RecheckTurn(key, e)
                    && history.File.CanTrustKill(
                        e,
                        CoveringOf(m),
                        routes.RouteOf[m.Id],
                        Host,
                        SuiteOf(m),
                        SetupOf(m),
                        SetupOf(m)))
                .Select(m => m.Id).ToHashSet()
            : [];

    /// <summary>Warm mutants last run saw survive, decided as the run decides a survivor
    /// (<paramref name="survivorDecision"/>), less those <paramref name="readTwice"/> already reads twice.</summary>
    public HashSet<int> SurvivedLastRun(IEnumerable<Mutant> warmCovered, IReadOnlySet<int> readTwice,
        Func<Mutant, SuiteDecision> survivorDecision) =>
        Loaded is { } history
            ? warmCovered.Where(m => !readTwice.Contains(m.Id) && history.Keys.TryGetValue(m.Id, out var key)
                    && history.File.Entries.TryGetValue(key, out var e)
                    && survivorDecision(m) is var d
                    && RunHistory.SurvivedLastRun(e, d.Covering, d.Route, d.Host, d.Setup))
                .Select(m => m.Id).ToHashSet()
            : [];

    /// <summary>Warm mutants the history saw killed under the same code and tests, less the warm-first ones, which go
    /// on to a cold run anyway. A first-touch mutant left warm past the reroute budget is matched on its first-touch
    /// mark, since its covering tests move between runs.</summary>
    public HashSet<int> KilledLastRun(IEnumerable<Mutant> warmCovered) =>
        Loaded is { } history
            ? warmCovered.Where(m => !routes.WarmFirstRouted.Contains(m.Id) && history.Keys.TryGetValue(
                    m.Id,
                    out var key)
                    && history.File.Entries.TryGetValue(key, out var e)
                    && RunHistory.KilledLastRun(e, CoveringOf(m), routes.RouteOf[m.Id], ColdCoveringOf(m), SuiteOf(m),
                        Host, SetupOf(m), FirstTouchMarkOf(m)))
                .Select(m => m.Id).ToHashSet()
            : [];

    /// <summary>Whether last run's entry for <paramref name="m"/> is a survivor, whatever decided it.</summary>
    public bool SurvivedLast(Mutant m) => Loaded is { } history && history.Keys.TryGetValue(m.Id, out var key)
        && history.File.Entries.TryGetValue(key, out var e) && e.Verdict == HistoryVerdict.Survived;

    /// <summary>What the run observed of each mutant over several suites, for the history (ADR 0002), and the suite whose
    /// view of it the entry records. A kill is its killing suite's. A survivor is every suite's that ran it: its covering
    /// key is theirs as one (<see cref="RunHistory.Decided"/>) and it names each of their setups, so it is reused only
    /// under the same set. A mutant a suite took from the history isn't observed, so its entry carries over.</summary>
    public static (Dictionary<ulong, (Mutant Mutant, HistoryEntry Entry)> Observed, Dictionary<ulong, SuiteHistory> DecidedBy) MergeObserved(IReadOnlyList<(Suite Suite, SuiteHistory History)> suites,
        IReadOnlyList<Dictionary<ulong, (Mutant Mutant, HistoryEntry Entry)>> observed, RunOutcome outcome)
    {
        var merged = new Dictionary<ulong, (Mutant, HistoryEntry)>();
        var decidedBy = new Dictionary<ulong, SuiteHistory>();
        foreach (var key in observed.SelectMany(o => o.Keys).Distinct())
        {
            var m = observed.First(o => o.ContainsKey(key))[key].Mutant;
            var status = outcome.StatusOf(m);
            if (SuiteVerdicts.IsKill(status))
            {
                // The first suite whose kill stands is the only one: no later suite ran it.
                var k = Enumerable.Range(0, suites.Count).FirstOrDefault(
                    i => suites[i].Suite.Considers(m) && SuiteVerdicts.IsStandingKill(suites[i].Suite.Ledger[m.Id]), -1);
                if (k < 0 || !observed[k].TryGetValue(key, out var kill))
                {
                    continue;
                }
                merged[key] = (m, kill.Entry with { Source = suites[k].History.SourceOf(m) });
                decidedBy[key] = suites[k].History;
            }
            else if (status == MutantStatus.Survived)
            {
                var by = Enumerable.Range(0, suites.Count)
                    .Where(i => suites[i].Suite.Considers(m)
                        && suites[i].Suite.Ledger.StatusOf(m.Id) == MutantStatus.Survived)
                    .ToList();
                if (by.Count == 0 || by.Any(i => !observed[i].ContainsKey(key)))
                {
                    continue;
                }
                var first = by.MinBy(i => suites[i].History.SetupOf(m), StringComparer.Ordinal);
                var entry = observed[first][key].Entry;
                if (by.Count > 1)
                {
                    SuiteDecision Observed(int i)
                    {
                        var seen = observed[i][key].Entry;
                        return new SuiteDecision(seen.Covering ?? 0, seen.Route, suites[i].History.SuiteOf(m),
                            suites[i].History.SetupOf(m), suites[i].History.Host);
                    }

                    var decided = RunHistory.Decided(by.Select(Observed).ToList());
                    entry = entry with
                    {
                        Covering = decided.Covering,
                        // Each suite's tests are only its own part of the verdict.
                        Tests = null,
                        Member = null,
                        Sources = by.Select(i => suites[i].History.SourceOf(m)).OrderBy(
                                src => src.Setup,
                                StringComparer.Ordinal)
                            .ToList(),
                    };
                }
                merged[key] = (m, entry with { Source = suites[first].History.SourceOf(m) });
                decidedBy[key] = suites[first].History;
            }
        }
        return (merged, decidedBy);
    }
}
