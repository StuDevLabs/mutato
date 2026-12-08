using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Mutato;

namespace Mutato.Cli;

internal static partial class Orchestrator
{
    /// <summary>
    /// One suite of a run and everything it scores with (ADR 0002): its test assembly and host, its worker pool, its
    /// coverage pass and the routing that follows from it, then its sweep, recorded into its own ledger. The run builds
    /// once, then drives each suite through <see cref="SettleHostAsync"/>, <see cref="CoverAsync"/>, <see cref="Route"/>
    /// and <see cref="SweepAsync"/>, and reports from what they left here.
    /// </summary>
    private sealed class SuiteRun : IDisposable
    {
        public SuiteRun(RunPlan plan, string tests, IdBases? idBases, IReadOnlyList<BuiltTarget> targets,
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

        /// <summary>The suite as the run's reports name it (<see cref="SuiteVerdicts.Names"/>).</summary>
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
        private bool Several => Count > 1;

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
        /// <summary>Whether the sweep ran (an aborted run stops before later suites).</summary>
        public bool Swept
        {
            get; private set;
        }
        /// <summary>The mutants this suite's sweep would run as routed, before anything is reused or dropped: what a
        /// survivor's history entry records as decided by it.</summary>
        public HashSet<int> Runs
        {
            get; private set;
        } = [];
        /// <summary>The coverage pass and routing, then the sweep, in wall time, for the summary's line per suite.
        /// </summary>
        public TimeSpan CoverWall
        {
            get; set;
        }
        public TimeSpan SweepWall
        {
            get; private set;
        }
        /// <summary>The run's clock when the sweep started.</summary>
        public TimeSpan SweepStart
        {
            get; private set;
        }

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

        /// <summary>Whether <paramref name="m"/> is a mutant of a target this suite reaches.</summary>
        public bool Reaches(Mutant m) => reached.Contains(TargetIndexOf(Targets, m.Id));

        /// <summary>Whether this suite reaches target <paramref name="k"/> of the run.</summary>
        public bool Reaches(int k) => reached.Contains(k);

        /// <summary>The mutants of <paramref name="catalog"/> this suite tests: its targets'.</summary>
        public IReadOnlyList<Mutant> Mine(IReadOnlyList<Mutant> catalog) =>
            Reach.Count == Targets.Count ? catalog : catalog.Where(Reaches).ToList();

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
        public WorkerPool Pool
        {
            get; private set;
        } = null!;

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
        private Func<string?, RecheckRecord?>? rememberedRecheck;

        // ---- the coverage pass and its routing --------------------------------------------------------------------
        public BaselineOutcome Baseline
        {
            get; private set;
        } = null!;
        public BaselineOutcomeView RecheckView
        {
            get; private set;
        } = null!;
        public CoverageData Coverage
        {
            get; private set;
        } = null!;
        public MemoryRecord? MemoryRemembered
        {
            get; private set;
        }
        public MemoryPlan Memory
        {
            get; private set;
        } = null!;
        public LaneGrowth? Growth
        {
            get; private set;
        }
        public List<Mutant> Warm
        {
            get; private set;
        } = [];
        public List<Mutant> Cold
        {
            get; private set;
        } = [];
        public LoadedHistory? History
        {
            get; private set;
        }
        public Dictionary<int, string[]> KnownKillers
        {
            get; private set;
        } = new();
        public string HistoryHost
        {
            get; private set;
        } = "";
        private TestCodeFingerprint?[]? testCodes;
        // Test code that can't be read matches nothing, so nothing is reused.
        private readonly string unreadable = Guid.NewGuid().ToString("N");
        public uint[] SuiteNamesOf
        {
            get; private set;
        } = [];
        public ColdBudget ColdBudget
        {
            get; private set;
        }
        public HashSet<int> MarkedFirstTouch
        {
            get; private set;
        } = [];
        public FirstTouchScan FirstTouch
        {
            get; private set;
        } = null!;
        public List<Mutant> WarmFirst
        {
            get; private set;
        } = [];
        public List<Mutant> OffFlow
        {
            get; private set;
        } = [];
        /// <summary>The mutants in <see cref="WarmFirst"/> for a hit under a type initializer (#825) alone.</summary>
        public HashSet<int> TypeInitFirst
        {
            get; private set;
        } = [];
        public bool RecheckUnanswered
        {
            get; private set;
        }
        /// <summary>This suite's verdicts, owned in one place: its phases record into it, the report snapshots it.
        /// </summary>
        public VerdictLedger Ledger
        {
            get;
        } = new();
        public List<Mutant> WarmCovered
        {
            get; private set;
        } = [];
        public int NoCoverage
        {
            get; private set;
        }
        public TimeSpan TCoverage
        {
            get; private set;
        }
        public Dictionary<int, HistoryRoute> RouteOf
        {
            get;
        } = new();
        public HashSet<int> WarmFirstRouted
        {
            get; private set;
        } = [];

        // ---- the sweep ---------------------------------------------------------------------------------------------
        public ReuseOutcome? Reuse
        {
            get; private set;
        }
        public WarmSweep Sweep
        {
            get; private set;
        } = null!;
        public ColdPhaseOutcome ColdOutcome
        {
            get; private set;
        } = null!;
        public IsolationAudit? Audit
        {
            get; private set;
        }
        public WarmRecycles AuditRecycles
        {
            get; private set;
        }
        public TimeSpan TWarm
        {
            get; private set;
        }
        public TimeSpan TAudit
        {
            get; private set;
        }

        // A cold mutant is decided by the whole suite, which the suite fingerprint already checks. Its covering tests
        // are whichever touched a static constructor first, which moves from run to run (lunr: 53 of 105 reused
        // survivors lost between two identical runs), so they don't key it.
        private static readonly string[] ColdCovering = [CoverageMap.Sentinel + "\0cold"];

        public string SetupOf(Mutant m) => Setups[TargetIndexOf(Targets, m.Id)];

        private string AllCodeOf(int k) => testCodes?[k]?.All ?? unreadable;

        private string CodeOf(int k, string name) => testCodes?[k]?.Of(name) ?? unreadable;

        public uint SuiteOf(Mutant m) => SuiteNamesOf[TargetIndexOf(Targets, m.Id)];

        /// <summary>The mutants an earlier run's pass found first-touch only, under the same member and suite (#611).
        /// </summary>
        public uint FirstTouchKeyOf(Mutant m) => RunHistory.FirstTouchKey(SuiteOf(m), m.MemberHash);

        /// <summary>The first-touch mark this run gives a mutant: its pass, or an earlier run's mark that still holds,
        /// found it.</summary>
        public uint? FirstTouchMarkOf(Mutant m) => FirstTouch.AllFirstTouch.Contains(m.Id) || MarkedFirstTouch.Contains(
            m.Id)
            ? FirstTouchKeyOf(m)
            : null;

        /// <summary>What decides a covered mutant, for the history to record and for reuse to compare: its route, and its
        /// covering tests by name and by their code. Either way, the mutant's own member is part of what decided it
        /// (RunHistory.Covering).</summary>
        public uint CoveringOf(Mutant m)
        {
            var k = TargetIndexOf(Targets, m.Id);
            return RunHistory.Covering(RouteOf.GetValueOrDefault(m.Id) == HistoryRoute.Cold
                ? ColdCovering
                : (Coverage.Map.GetValueOrDefault(m.Id) ?? [])
                    .Select(u => u == CoverageMap.Sentinel
                        ? u + "\0" + AllCodeOf(k)
                        : Coverage.Names.NameOf(u) + "\0" + CodeOf(k, Coverage.Names.NameOf(u))), m.MemberHash);
        }

        /// <summary>How this suite decides a mutant, as the run history keys it.</summary>
        public SuiteDecision DecisionOf(Mutant m) =>
            new(CoveringOf(m), RouteOf.GetValueOrDefault(m.Id), SuiteOf(m), SetupOf(m), HistoryHost);

        /// <summary>Whether this suite has a say on <paramref name="m"/>: it reaches its target, and no earlier suite
        /// killed it.</summary>
        public bool Considers(Mutant m) => Reaches(m) && !KilledBefore.Contains(m.Id);

        /// <summary>A warm mutant's covering key had it gone cold (#611): a first-touch mutant left warm past the reroute
        /// budget is matched on its first-touch mark, since its covering tests move between runs.</summary>
        public static uint ColdCoveringOf(Mutant m) => RunHistory.Covering(ColdCovering, m.MemberHash);

        /// <summary>Before the UI exists: the target files the tests compile in (#572), and the host the suite runs on.
        /// False, after saying why, when no host can run it.</summary>
        /// <param name="gated">The host a found suite's gate settled right after its build (#765), which isn't asked
        /// twice.</param>
        public async Task<bool> SettleHostAsync(IReadOnlyList<Mutant> catalog, CancellationToken abort,
            string? gated = null)
        {
            // A target file the test project compiles into itself (#572): a survivor there may be tested after all, and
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
                    await ReportServerModeProbeAsync(Tests, TestDir, Refusal.UnbindableHost, abort);
                }
                return false;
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
        }

        /// <summary>A selection the bare cold exec can't spell would let the tests it leaves out decide cold verdicts:
        /// refused before the baseline spends anything.</summary>
        public string? SelectionProblem() => ColdSelectionProblem(Plan.Selection, EffHost, Tests, TestDir);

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
                EffHost,
                IdBases);
            Pool.TraceRun = run;
            // #334: a worker that keeps failing to bind one assembly name says so, unprompted, and the
            // run says it once. Loud on FIRST fire only — the same rule the recycle warning follows
            // below; the summary note and the trust banner carry the totals. Report only: this never
            // recycles anything and never moves a budget.
            Pool.OnFirstRecurringBind = b => ui.Note(
                $"  ! a warm worker has asked for {b.Assembly} at least {b.Count:N0} times and never got it. Nothing caches a "
                + "failed bind, so every reflection touch re-fails and the runtime pins an exception per attempt — "
                + "the shape that slows reruns down. Usually a version skew; the version above is the one asked for.");
        }

        /// <summary>The fingerprint of the tests' output directory (<see cref="RecheckMemory.BuildFingerprint"/>), taken
        /// right after the build: before precompiling and before any worker starts, so nothing this run writes beside the
        /// tests is in it. Null when the run has no history or no recheck to remember.</summary>
        public ulong? BuiltFingerprint
        {
            get; init;
        }

        /// <summary>Whether <paramref name="t"/> was compiled with /optimize+: only csc-mutato acts on the switch.</summary>
        private bool Optimized(BuiltTarget t) =>
            Plan.Optimize && InstrumentationRequest.FrontEndFor(t.Project) == InstrumentationFrontEnd.Csc;

        /// <summary>Whether a target this suite reaches was compiled optimized: what makes <c>--no-optimize</c> worth
        /// naming when its baseline is red. An F#-only suite's isn't, whatever the run's other suites test.</summary>
        private bool ReachesOptimized => Reach.Any(k => Optimized(Targets[k]));

        /// <summary>This suite's setups, and what the second unmutated pass can take from the run history (#549).
        /// <paramref name="historyFile"/> is the history as the run read it at the start.</summary>
        public void PrepareHistory(RunHistory? historyFile)
        {
            var suiteId = Plan.TestsProject is { } setupProject
                ? HistoryStore.SuiteId(setupProject)
                : Path.GetFileName(Tests);

            var runnerSettings = RunHistory.RunnerSettingsOf(Tests);
            // A suite the selection leaves nothing in opens no pool, and takes no part in the history.
            var runtime = Pool?.RuntimeSetup ?? "";

            string Setup(BuiltTarget t, bool optimized) => RunHistory.SetupOf(
                suiteId,
                RunHistory.TargetFrameworkOf(Path.Combine(TestDir, t.TargetFileName)),
                Plan.Bt.Configuration,
                Plan.Selection,
                optimized,
                runnerSettings,
                runtime);

            Setups = Targets.Select(t => Setup(t, Optimized(t))).ToArray();
            // The suite-wide records describe every target it reaches, so they are optimized when any of those is: a
            // suite that reaches an F# target first and a C# one after must not read the memory measured unoptimized.
            HistorySetup = Setup(Targets[Reach[0]], ReachesOptimized);

            TestBuild = historyFile is not null && Plan.Recheck != RecheckMode.Off ? BuiltFingerprint : null;
            // Only the default recheck takes the history's answer: --recheck asks for the pass itself. The files are read
            // again when the answer would be taken, every reached target's as at the start (the suite's records are in
            // those), so a failed pass another run saved since the start still counts.
            rememberedRecheck = TestBuild is { } builtTests && Plan.Reuse
                && Plan.Recheck == RecheckMode.Auto && Plan.HistoryPaths is { } historyPaths
                && Reach.Select(k => historyPaths[k]).ToList() is var recheckPaths
                ? host =>
                {
                    RecheckRecord? Taken(
                        RunHistory h) => RecheckMemory.Skippable(h, builtTests, VerdictEpoch.Engine,
                        host ?? EffHost, HistorySetup, RunHistory.Today);

                    return Taken(historyFile!) is null
                        ? null
                        : Taken(
                            RunHistory.Union(recheckPaths.Select(p => RunHistory.Load(p, TextWriter.Null)).ToList()));
                }
            : null;
        }

        /// <summary>The coverage pass (one worker): baseline + which tests cover each mutant, and the gates a baseline
        /// must pass before anything is scored against it. Null when the run goes on (under --baseline-only, to
        /// <see cref="ReportBaselineOnly"/>; for a suite the selection leaves nothing, <see cref="Skipped"/>); otherwise
        /// the exit code it ends with, after saying why.</summary>
        public async Task<int?> CoverAsync(RunUi ui, Activity? run, AbortSignal abort)
        {
            // A red baseline stays red on every host. Retrying it on another host would only hide a test
            // that is flaky or depends on parallel timing, and the mutant runs would meet that test again.
            if (await RunBaselineAsync(Pool, ui, TestDir, Plan.Recheck, run, attempt: 1, rememberedRecheck,
                    (Plan.TestsProject, Plan.Selection)) is not { } baseline)
            {
                return abort.Aborted ? 130 : 1;
            }
            if (abort.Aborted)
            {
                await ui.StopAsync();
                Console.Error.WriteLine($"aborted ({abort.Why}) after the baseline — no mutants were scored.");
                return 130;
            }
            // "Green" means the suite ran and nothing failed — a baseline that ran NO tests is not
            // green, it is unmeasured (#362), and the gate below refuses it before it can score.
            ui.BaselineResult(baseline.Failed == 0 && baseline.Passed > 0, baseline.Passed, baseline.Failed,
                baseline.Cases);
            // Said once, plainly: mutato changed how a test library behaves inside its own hosts.
            foreach (var q in baseline.Quirks.Where(q => q.Outcome == SuiteQuirks.Outcome.Applied))
            {
                ui.Note(
                    $"  quirks    : {q.Detail} — snapshot-name uniqueness check relaxed so warm lanes can rerun tests");
            }
            // Before anything is scheduled, and before --baseline-only returns: a suite that cannot be
            // run twice in one process makes every warm verdict suspect, which is worth knowing whether
            // or not this run goes on to mutate anything.
            RecheckView = new BaselineOutcomeView(baseline.Passed, baseline.Recheck, baseline.RecheckFile,
                baseline.RememberedRecheck,
                RecheckLeak.Read(baseline.Passed, baseline.Recheck, baseline.RecheckFile, baseline.CovFile));
            RecheckLeak.Discard(baseline.RecheckFile);
            FirstTouchScan.ReportIdempotence(ui, RecheckView);
            Baseline = baseline;

            // A baseline that ran NO tests must not green anything (#362). The red gate below only
            // tests for failures, and 0 passed / 0 failed is not red — so a host that mis-parses its
            // arguments, a filter that matches nothing, or an adapter that fails discovery quietly
            // would all sail through to a published score (FusionCache on xunit.v3 4.x: "baseline
            // green (0 tests)", 51 cold mutants Killed off the host rejecting its own argv, 100%).
            // The engine refuses to say rather than fabricate: abort, naming the host and the
            // filter so the cause is visible. --baseline-only reports it as a failure too — its
            // whole job is "would a real run be trustworthy?", and the answer here is no.
            if (baseline.Passed == 0 && baseline.Failed == 0)
            {
                // One suite of several that the selection leaves nothing in is passed by, and said (ADR 0002); a
                // selection that leaves nothing in any is refused once every suite has had its pass.
                if (Several && Plan.Selection is { } selection)
                {
                    Skip(ui, $"{selection.Describe()} leaves it no test to run (or its host found none)");
                    return null;
                }
                return await RefuseEmptyBaselineAsync(ui, abort);
            }

            // A red baseline poisons every verdict downstream (a mutant "killed" by a test that
            // fails anyway proves nothing) — stop here instead of reporting unreliable numbers.
            if (baseline.Failed != 0 && !Plan.BaselineOnly)
            {
                await ui.StopAsync();
                Console.Error.WriteLine(
                    $"baseline NOT green{(Several ? $" in {Name}" : "")}: {baseline.Passed} passed, {baseline.Failed} failed — aborting, mutation verdicts against a failing suite are meaningless.");
                if (File.Exists(baseline.CovFile + ".fail"))
                {
                    Console.Error.WriteLine("first failures:");
                    foreach (var l in File.ReadLines(baseline.CovFile + ".fail").Take(10))
                    {
                        Console.Error.WriteLine("  " + l);
                    }
                }
                foreach (var l in ExplainFailures(baseline, named: 10))
                {
                    Console.Error.WriteLine(l);
                }
                if (InjectedCodeHintIn(baseline.CovFile + ".fail") is { } injected)
                {
                    Console.Error.WriteLine(injected);
                }
                if (ConfigurationHint(Plan.Bt.Configuration, ReachesOptimized) is { } hint)
                {
                    Console.Error.WriteLine(hint);
                }
                // Last, so it is what the user reads: what they can do about it. The run never does it for them (#856).
                foreach (var l in RedBaselineChoices(Name, baseline.Failed, BaselineFailures.ReadFailed(
                    baseline.CovFile),
                             Several))
                {
                    Console.Error.WriteLine(l);
                }
                return 1;
            }
            return null;
        }

        private static string? InjectedCodeHintIn(string failFile) =>
            File.Exists(failFile) ? InjectedCodeHint(File.ReadLines(failFile)) : null;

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
        private void Skip(RunUi ui, string why)
        {
            Skipped = why;
            ui.Note($"  suite     : {Name} skipped — {why}");
        }

        /// <summary>A baseline that ran no tests, refused: the run stops with 1.</summary>
        public async Task<int> RefuseEmptyBaselineAsync(RunUi ui, AbortSignal abort)
        {
            await ui.StopAsync();
            Console.Error.WriteLine(
                $"baseline ran NO tests (host: {(EffHost.Length > 0 ? EffHost : "not settled")}, test selection: {Plan.Selection?.Describe() ?? "<none>"}) — aborting; "
                + "a suite that did not run cannot green a baseline.");
            Console.Error.WriteLine(
                "check that the host can discover this suite (try --host mtp, or --host vstest) and that any --test-class "
                + "and --exclude-test-class leave a class with tests; --baseline-only re-checks without mutating.");
            // Turn that "check…" into an answer: ask the suite's own runner, over server mode,
            // whether IT can see any tests. Discovery only, and it binds no platform type, so it
            // separates "mutato's host did not bind this suite" from "this suite has no tests" —
            // the one distinction the empty baseline cannot make on its own.
            await ReportServerModeProbeAsync(Tests, TestDir, Refusal.EmptyBaseline, abort.Token, Plan.Selection);
            return 1;
        }

        /// <summary>Whether this suite's coverage pass saw no test reach any mutant (#821): read from the pass's coverage
        /// file when <see cref="Route"/> hasn't loaded it (--baseline-only).</summary>
        public bool ReachedNothing => Coverage is { } routed ? routed.ReachedNothing
            : !File.Exists(Baseline.CovFile) || CoverageMap.Load(Baseline.CovFile).ReachedNothing;

        /// <summary>--baseline-only, once every suite has had its pass and the UI has stopped: what this suite's baseline
        /// found, and the exit code it asks for.</summary>
        public int ReportBaselineOnly()
        {
            var baseline = Baseline;
            if (File.Exists(baseline.CovFile + ".fail"))
            {
                // No cause named: a red baseline can be the suite's own failure, the instrumented build, or mutato's
                // in-process host (#766), and telling them apart needs a run without mutato (#391).
                Console.WriteLine(Several
                    ? $"  first baseline failures in {Name} (from the suite itself, or mutato's instrumentation or host; `dotnet test` tells them apart):"
                    : "  first baseline failures (from the suite itself, or mutato's instrumentation or host; `dotnet test` tells them apart):");
                foreach (var l in File.ReadLines(baseline.CovFile + ".fail").Take(15))
                {
                    Console.WriteLine("    " + l);
                }
            }
            if (InjectedCodeHintIn(baseline.CovFile + ".fail") is { } injected)
            {
                Console.WriteLine("  " + injected);
            }
            if (baseline.Failed != 0)
            {
                foreach (var l in ExplainFailures(baseline, named: 15))
                {
                    Console.WriteLine(l);
                }
            }
            if (baseline.Failed != 0 && ConfigurationHint(Plan.Bt.Configuration, ReachesOptimized) is { } hint)
            {
                Console.WriteLine("  " + hint);
            }
            // The folder lines the sweep would have said: none follows (--baseline-only, doctor --run).
            foreach (var line in new[] { FolderWritesLine(), CopyFailureLine() })
            {
                if (line is not null)
                {
                    Console.WriteLine(line);
                }
            }
            // 1, not 2: a red baseline is "no trustworthy result", and 2 means only "below break".
            return baseline.Failed == 0 ? ExitCodes.Completed : ExitCodes.NoResult;
        }

        /// <summary>What a red baseline's failures share, and a bin/&lt;config&gt;/ path they name that mutato built
        /// elsewhere (#828), for the report that lists the first <paramref name="named"/> of them.</summary>
        private List<string> ExplainFailures(BaselineOutcome baseline, int named) =>
            BaselineFailures.Explain(baseline.CovFile, baseline.Failed, named, Plan.Bt.Configuration,
                Environment.CurrentDirectory, Plan.TestsProject, Plan.Bt.Isolated, TestDir);

        /// <summary>The coverage pass in brief, for `mutato doctor --run`: its counts, cost and each case's time.</summary>
        public BaselineDigest Digest()
        {
            var baseline = Baseline;
            var coverage = File.Exists(baseline.CovFile) ? CoverageMap.Load(baseline.CovFile) : null;
            var cases = coverage is null
                ? []
                : coverage.CaseMs
                    .Select(
                        kv => new CaseTime(
                            coverage.ReportNameOf(kv.Key),
                            WarmTimeShare.ClassOf(kv.Key, coverage),
                            kv.Value))
                    .ToList();
            bool? idempotent = baseline.Recheck is not { Unsupported: false } r
                ? null
                : r.Failed == 0 && r.Passed >= baseline.Passed;
            return new BaselineDigest(
                Name.Length > 0 ? Name : Path.GetFileNameWithoutExtension(Tests),
                baseline.Passed,
                baseline.Failed,
                baseline.SuiteWallMs,
                baseline.SuiteCpu,
                baseline.FirstPassPeakBytes,
                cases,
                idempotent);
        }

        /// <summary>What the coverage pass decides before anything runs: the lanes memory allows, which mutants go
        /// cold, warm, warm-first or off-flow, and which no test covers (recorded NoCoverage). Reads this suite's view
        /// of the run history (<paramref name="historyFile"/>, keyed by <paramref name="historyKeys"/>).</summary>
        public void Route(RunUi ui, IReadOnlyList<Mutant> catalog, RunHistory? historyFile,
            Dictionary<int, ulong>? historyKeys, Stopwatch sw)
        {
            var baseline = Baseline;
            Coverage = CoverageMap.Load(baseline.CovFile);
            var coverage = Coverage;
            // The lanes and cold runs memory has room for (#609): fewer lanes where a test process grows too far for the
            // run's own concurrency to fit. Sized here, before anything reads the lane count; said with the slow-test
            // note, last before the sweep.
            MemoryRemembered = historyFile?.Memory.FirstOrDefault(r => r.Setup == HistorySetup);
            Memory = MemoryPlan.Size(Plan.Workers, Plan.WorkersSet, MemoryLimit.Bytes, Environment.WorkingSet,
                baseline.FirstPassPeakBytes, MemoryRemembered);
            if (Memory.Capped)
            {
                Plan = Plan with { Workers = Memory.Lanes };
            }
            // Left to the default, the warm sweep may grow past physical cores when the suite mostly waits
            // (LaneSizing). Cold runs keep the count they had: the ones held only to the memory limit follow
            // physical cores, so more lanes can't take them past the memory the run has. Not where memory already holds
            // the lanes below that count.
            if (!Plan.WorkersSet && !Memory.Heavy && LaneSizing.CpuTarget(Plan.Workers, CpuTopology.PhysicalCores(),
                    Environment.ProcessorCount,
                    baseline.SuiteCpu, TimeSpan.FromMilliseconds(baseline.SuiteWallMs)) is var target && target > Plan.Workers)
            {
                Growth = new LaneGrowth(target, Plan.Workers, Memory.BudgetBytes);
                ui.Note($"  lanes     : up to {target} warm lanes, from {Plan.Workers}, as memory allows: the coverage pass kept "
                    + $"{baseline.SuiteCpu / TimeSpan.FromMilliseconds(baseline.SuiteWallMs):F2} core(s) busy, so its tests mostly wait · -w sets a count");
            }
            if (coverage.CaseEnvelope.Count > 0)
            {
                ui.Note($"  envelope guard armed: {coverage.CaseEnvelope.Count} tests declared a baseline operation size (max {coverage.CaseEnvelope.Values.Max():F0})"
                    + (coverage.CaseEnvelope.Count <= 3
                        ? $" [{string.Join(" | ", coverage.CaseEnvelope.Keys.Select(k => k.Length > 60 ? k[..60] : k))}]"
                        : ""));
            }

            // Type-initialization code: .cctor bodies and initializers by name, plus the helpers only
            // they reach (StaticInitReach in csc-mutato). Each runs once per process, before any warm
            // mutant is active, so a warm lane would report it Survived without ever running it.
            // A lazy static initialization (LazyStaticInit, #569) runs its check on every call, but only
            // the first decides anything, and a warm lane has made that one before the mutant is active.
            Cold = catalog.Where(m => m.RunsOncePerProcess).ToList();
            Warm = catalog.Where(m => !m.RunsOncePerProcess).ToList();
            var (warm, cold) = (Warm, Cold);

            // A static-init-only helper is routed cold by inference, unlike a .cctor body, so it only
            // needs the cold run if the coverage pass saw it execute. One it never saw (a branch
            // initialization never takes, a type no test touches) stays warm, where it is scored
            // NoCoverage: a green cold run would call it a survivor though the site never ran.
            // Initialization during discovery still counts: coverage records it under "*".
            // A lazy static initialization (#569) is routed the same way, by syntax, and owes the same coverage.
            // In a run with several suites a .cctor body owes it too (ADR 0002): a suite whose tests never load the type
            // would pay a full-suite cold run for it and score a survivor it never ran.
            var unrunHelpers = cold.Where(
                m => (Several || m.IsStaticInit || m.IsLazyInit) && !coverage.Map.ContainsKey(m.Id)).ToList();
            if (unrunHelpers.Count > 0)
            {
                var back = unrunHelpers.ToHashSet();
                cold.RemoveAll(back.Contains);
                warm.AddRange(unrunHelpers);
            }

            // "*" is the runtime's process sentinel: the mutant executed where no test was
            // attributable — fixture construction, ASP.NET host startup, TestServer request
            // threads (the ambient test context doesn't flow there). No uid list can re-run
            // that context: a warm host matches nothing on "*", runs zero tests, and the
            // passed-count gate can only guess (Swashbuckle: 21/30 mutants scored Killed on
            // no evidence). Like .cctor mutants these are not warm-schedulable — replay each
            // against the FULL suite in a fresh process (the cold phase), where startup
            // re-executes and the verdict is observed, not inferred.
            //
            // That reasoning needs the mutant to have ONLY "*". One that also has named covering tests
            // can be run warm against those first (#387): a test failing there is an observed kill, so
            // only a mutant that gets through them still owes the cold run that replays "*".
            var starCovered = warm.Where(
                m => coverage.Map.TryGetValue(m.Id, out var u) && u.Contains(CoverageMap.Sentinel)).ToList();
            if (starCovered.Count > 0)
            {
                var starOnly = starCovered.Where(m => coverage.Map[m.Id].Length == 1).ToList();
                var reroute = starOnly.ToHashSet();
                warm.RemoveAll(reroute.Contains);
                cold.AddRange(starOnly);
                ui.Note(
                    $"  {starCovered.Count} mutant(s) covered outside any test context (fixture/app-startup) → {starOnly.Count} cold full-suite runs, "
                    + $"{starCovered.Count - starOnly.Count} warm first on their named tests, cold only if they survive");
            }

            // The run history: what earlier runs learned about each mutant (#501, #502). Read before the first-touch
            // scan, which takes the marks earlier runs left (#611).
            // Named by the file of the first target this suite reaches.
            History = (Plan.HistoryPaths?[Reach[0]] ?? Plan.HistoryPath) is { } historyPath && historyFile is not null
                && historyKeys is not null
                ? LoadHistory(historyPath, historyFile, historyKeys, Plan, catalog, coverage, ui)
                : null;
            var history = History;
            KnownKillers = history?.KnownKillers ?? new Dictionary<int, string[]>();

            // What decides each covered mutant, for the history to record and for reuse to compare: its route, and its
            // covering tests by name and by their code.
            HistoryHost = baseline.WorkerHost ?? EffHost;
            // One per target: a target's own code is left out of what its tests reach, since its mutants are keyed by
            // their own member, but every other target's is in, so an edit to one target re-runs the reused verdicts of
            // another whose tests reach it, as a run of that other target alone would.
            // Only the targets this suite reaches: it has no mutant of another.
            testCodes = history is not null
                ? Targets.Select((t, k) => Reaches(k)
                    ? FingerprintTestCode(Tests, [t.TargetFileName], coverage, k == Reach[0] ? ui : null,
                        Plan.TestsProject is { } testsProject
                            ? Path.GetDirectoryName(Path.GetFullPath(testsProject))
                            : null)
                    : null)
                    .ToArray()
                : null;
            SuiteNamesOf = Targets.Select((_, k) => RunHistory.Fingerprint(coverage.CaseMs.Keys
                .Concat(coverage.Names.Uids).Distinct()
                .Select(coverage.Names.NameOf).Append(CoverageMap.Sentinel + "\0" + AllCodeOf(k)))).ToArray();

            // 2b. First-touch-only reroute (#170). Diff the two unmutated coverage passes: a mutant
            // covered in pass 1 and absent in pass 2 lives in code that executes ONCE per process —
            // behind a static memo, a Lazy<T>, one-time registration. A warm lane can never evaluate it
            // honestly, because by the time the lane reaches it some earlier mutant has already filled
            // the cache: the mutation goes inert (a false Survivor), and the leftovers it froze go on to
            // falsely kill the equivalent mutants that share the lane. This generalises the .cctor
            // reroute above from a NAME CHECK to a MEASUREMENT, so it also catches the cases a name
            // cannot see. The fix is the same: evaluate them in a fresh process, where they are the
            // first toucher and the verdict is observed rather than inferred.
            ColdBudget = ColdBudget.For(baseline.SuiteWallMs);
            // The history's answer names mutants by key; this run's ids for them.
            IReadOnlySet<int>? rememberedFirstTouch = null;
            if (baseline.RememberedRecheck is { } remembered && historyKeys is not null)
            {
                var keyed = remembered.FirstTouch.ToHashSet();
                rememberedFirstTouch = historyKeys
                    .Where(kv => keyed.Contains(kv.Value))
                    .Select(kv => kv.Key)
                    .ToHashSet();
            }
            MarkedFirstTouch = history is null
                ? new HashSet<int>()
                : catalog.Where(m => history.Keys.TryGetValue(m.Id, out var key)
                        && history.File.Entries.TryGetValue(key, out var e)
                        && RunHistory.MarkedFirstTouch(e, FirstTouchKeyOf(m), HistoryHost, SetupOf(m)))
                    .Select(m => m.Id).ToHashSet();
            FirstTouch = new FirstTouchScan(
                RecheckView,
                coverage.Map,
                warm,
                cold,
                Plan.Workers,
                ColdBudget.EstimatedRunMs,
                rememberedFirstTouch,
                MarkedFirstTouch);
            FirstTouch.Apply(ui);

            // After the scan: one it just moved cold is decided there and has nothing to confirm.
            // Off-flow kills still repeat in a fresh worker, as warm-first ones do: this is pooled-context
            // code, where a lane's leftovers are likeliest to show (#387).
            (WarmFirst, OffFlow) = CoverageMap.RouteByAttribution(
                warm,
                EnvKnobs.TypeInitFirst.Value == "0" ? coverage with { TypeInit = new HashSet<int>() } : coverage,
                FirstTouch.AllFirstTouch);
            if (OffFlow.Count > 0)
            {
                ui.Note(
                    $"  {OffFlow.Count} mutant(s) hit off their test's async flow, attributed to the test running then → warm, no cold run");
            }
            TypeInitFirst = WarmFirst.Where(m => coverage.TypeInit.Contains(m.Id)
                && !(coverage.Map.TryGetValue(m.Id, out var tests) && tests.Contains(CoverageMap.Sentinel)))
                .Select(m => m.Id).ToHashSet();
            if (TypeInitFirst.Count > 0)
            {
                ui.Note($"  {TypeInitFirst.Count} mutant(s) also ran under a type initializer, whose result other tests read without "
                    + "being credited → warm first on their named tests, cold only if they survive");
            }
            RecheckUnanswered = ((Plan.Recheck != RecheckMode.Off && !baseline.RecheckSkipped) || baseline.Quirks.Any(
                    q => q.Outcome != SuiteQuirks.Outcome.Applied))
                && !FirstTouch.Ran;
            if (RecheckUnanswered)
            {
                // Requested but no reply: the worker died or hung on the second pass.
                // Silence here would read as "checked, all fine" — the one thing it must not.
                ui.Note(
                    "  ! --recheck: the second unmutated pass did not complete — no idempotence check, no first-touch scan");
            }

            WarmCovered = CoverageMap.MarkCoverage(warm, coverage.Map, Ledger);
            TCoverage = sw.Elapsed;
            NoCoverage = warm.Count - WarmCovered.Count;
            if (ui.WantsCoverage)
            {
                // Named tests only: the sentinel is code run outside any test, which routes a mutant but is no test.
                var reached = WarmCovered.Select(m => m.Id).ToHashSet();
                ui.CoverageKnown(
                    warm.Where(m => !reached.Contains(m.Id)).Select(m => m.Id).ToList(),
                    catalog.Where(m => coverage.Map.ContainsKey(m.Id)).ToDictionary(
                        m => m.Id,
                        m => coverage.Map[m.Id].Count(t => t != CoverageMap.Sentinel)));
            }

            WarmFirstRouted = WarmFirst.Select(m => m.Id).ToHashSet();
            foreach (var m in WarmCovered)
            {
                RouteOf[m.Id] = WarmFirstRouted.Contains(m.Id) ? HistoryRoute.WarmFirst : HistoryRoute.Warm;
            }
            foreach (var m in cold)
            {
                RouteOf[m.Id] = HistoryRoute.Cold;
            }
            Runs = WarmCovered.Concat(cold).Select(m => m.Id).ToHashSet();
        }

        /// <summary>Before the sweep: an earlier suite killed these, so this one doesn't run them (ADR 0002).</summary>
        public void DropKilled(IReadOnlySet<int> killed)
        {
            KilledBefore = killed.ToHashSet();
            if (KilledBefore.Count == 0)
            {
                return;
            }

            WarmCovered.RemoveAll(m => KilledBefore.Contains(m.Id));
            Cold.RemoveAll(m => KilledBefore.Contains(m.Id));
            WarmFirst.RemoveAll(m => KilledBefore.Contains(m.Id));
            OffFlow.RemoveAll(m => KilledBefore.Contains(m.Id));
        }

        /// <summary>The mutants this suite killed, which no later suite runs.</summary>
        public IEnumerable<int> Kills(IReadOnlyList<Mutant> catalog) =>
            catalog.Where(m => Considers(m) && SuiteVerdicts.IsKill(Ledger.StatusOf(m.Id))).Select(m => m.Id);

        /// <summary>What the coverage pass saw the suite write into its output folder, and how the run keeps its
        /// processes apart for it (#880); null when it wrote nothing there.</summary>
        private string? FolderWritesLine() =>
            Pool.Folder.Writes is not { } writes ? null
                : Pool.Folder.Copies
                    ? $"  folder    : the tests write into their output folder ({writes.Describe()}) → every worker runs in "
                        + "a copy of its own"
                    : $"  ! folder  : the tests write into their output folder ({writes.Describe()}), and the {EffHost} host "
                        + "runs every process there: what one leaves can fail another's tests, and score a mutant Killed "
                        + "for it";

        /// <summary>The first copy of the tests' folder that couldn't be made (#880); null while every one has been.
        /// </summary>
        private string? CopyFailureLine() =>
            Pool.Folder.CopyFailure is { } copyFailure
                ? $"  ! folder  : a copy of the tests' output folder couldn't be made ({copyFailure}); a process without "
                    + "one ran in the build output itself"
                : null;

        /// <summary>The suite's sweep: reuse from the history, then the warm sweep, the cold phase beside it, the isolation
        /// audit and the snapshot recheck, all into <see cref="Ledger"/>. <paramref name="last"/> stops the run's clock
        /// before the UI's sweep ends, as the run's only sweep always has.</summary>
        /// <param name="survivorDecision">How the run decides a mutant, for a survivor's entry to be checked against:
        /// every suite's decision that would run it, as one (<see cref="RunHistory.Decided"/>). A kill's is its own
        /// suite's alone.</param>
        public async Task SweepAsync(RunUi ui, Activity? run, AbortSignal abort, Stopwatch sw, bool last,
            Func<Mutant, SuiteDecision> survivorDecision)
        {
            SweepStart = sw.Elapsed;
            Swept = true;
            var (plan, baseline, coverage, history, ledger) = (Plan, Baseline, Coverage, History, Ledger);
            var (warmCovered, cold, warmFirst, offFlow) = (WarmCovered, Cold, WarmFirst, OffFlow);
            var (coldBudget, firstTouch, routeOf, warmFirstRouted) = (ColdBudget, FirstTouch, RouteOf, WarmFirstRouted);
            var (pool, effHost, tests, testDir, historyHost) = (Pool, EffHost, Tests, TestDir, HistoryHost);

            // Every warm mutant in a source file, reused or not, lends its covering tests to that file's first-touch
            // reads (#701).
            var fileSiblings = warmCovered.ToList();
            var reuse = history is not null && plan.Reuse
                ? ReuseFromHistory(history, warmCovered, cold,
                    (m, e) => e.Verdict == HistoryVerdict.Survived ? survivorDecision(m) : DecisionOf(m), plan.TimeoutSec,
                    ledger, ui)
                : null;
            Reuse = reuse;
            if (reuse is { Reused.Count: > 0 })
            {
                // A reused mutant doesn't run, so it is neither warm-first nor off-flow this run: the cold-tail estimate,
                // the report's notes and the trace count only what runs.
                warmFirst.RemoveAll(m => reuse.Reused.Contains(m.Id));
                offFlow.RemoveAll(m => reuse.Reused.Contains(m.Id));
            }
            // Warm kills the history already saw on the same test (#502): a repeat needs no clean replay (#568), and
            // one read twice (off-flow, warm-first) no second reading. A type-init warm-first kill isn't read twice (#825).
            var readTwice = offFlow.Concat(warmFirst).Select(m => m.Id).Where(id => !TypeInitFirst.Contains(id))
                .ToHashSet();
            var killsSeenBefore = history is not null && plan.Reuse
                ? warmCovered.Where(m => history.Keys.TryGetValue(m.Id, out var key)
                        && history.File.Entries.TryGetValue(key, out var e) && !history.File.RecheckTurn(key, e)
                        && history.File.CanTrustKill(
                            e,
                            CoveringOf(m),
                            routeOf[m.Id],
                            historyHost,
                            SuiteOf(m),
                            SetupOf(m),
                            SetupOf(m)))
                    .Select(m => m.Id).ToHashSet()
                : [];
            var trustedKills = killsSeenBefore.Where(readTwice.Contains).ToHashSet();
            // Warm mutants last run saw survive: a kill now is read again in a fresh worker (#519). Off-flow and
            // warm-first kills are read twice already. Type-init warm-first kills aren't (#825), so they get this read as
            // any warm kill does: a fresh worker runs the type initializer again, with the mutant active.
            var survivedLastRun = history is not null
                ? warmCovered.Where(m => !readTwice.Contains(m.Id) && history.Keys.TryGetValue(m.Id, out var key)
                        && history.File.Entries.TryGetValue(key, out var e)
                        && survivorDecision(m) is var d
                        && RunHistory.SurvivedLastRun(e, d.Covering, d.Route, d.Host, d.Setup))
                    .Select(m => m.Id).ToHashSet()
                : [];

            // Warm mutants the history saw killed under the same code and tests: a survivor now is read again in a fresh
            // worker (#611). Warm-first survivors go on to a cold run anyway. A first-touch mutant left warm past the
            // reroute budget is matched on its first-touch mark, since its covering tests move between runs.
            var killedLastRun = history is not null
                ? warmCovered.Where(m => !warmFirstRouted.Contains(m.Id) && history.Keys.TryGetValue(m.Id, out var key)
                        && history.File.Entries.TryGetValue(key, out var e)
                        && RunHistory.KilledLastRun(e, CoveringOf(m), routeOf[m.Id], ColdCoveringOf(m), SuiteOf(m),
                            historyHost, SetupOf(m),
                            firstTouch.AllFirstTouch.Contains(m.Id) || MarkedFirstTouch.Contains(m.Id)
                                ? FirstTouchKeyOf(m)
                                : null))
                    .Select(m => m.Id).ToHashSet()
                : [];

            // Everything the cold phase will run. It stays open through the warm sweep, because a
            // warm-first mutant only joins it by surviving there.
            var coldQueue = Channel.CreateUnbounded<Mutant>();
            foreach (var m in cold)
            {
                coldQueue.Writer.TryWrite(m);
            }

            // 3. Warm phase: coverage-filtered, sharded across N workers (see WarmSweep).
            var sweep = new WarmSweep(
                pool,
                ui,
                coverage,
                warmCovered,
                plan.TimeoutSec,
                baseline.SuiteWallMs,
                abort.Token,
                ledger,
                confirmCold: (warmFirst.Select(m => m.Id).ToHashSet(), coldQueue.Writer),
                rereadKills: offFlow.Select(m => m.Id).ToHashSet(),
                typeInitFirst: TypeInitFirst,
                knownKillers: KnownKillers,
                trustedKills: trustedKills,
                survivedLastRun: survivedLastRun,
                replayTrusted: killsSeenBefore,
                killedLastRun: killedLastRun,
                fileSiblings: fileSiblings)
            {
                // The host the workers really built, since a TUnit host can fall back to the MTP one.
                SharedFailuresOn = SharedFailureRecheck.OnFor(historyHost,
                    EnvKnobs.SharedFailures.Value),
                FirstTouchLeftWarm = FirstTouch.LeftWarm,
                // A lane spinning far above the cores the suite keeps busy (#854): 0 when the coverage pass measured none.
                Spin = new SpinWatch(baseline.SuiteWallMs > 0
                    ? baseline.SuiteCpu.TotalMilliseconds / baseline.SuiteWallMs
                    : 0),
            };
            Sweep = sweep;
            // The prediction's second term, said out loud (#326). It is measured per run, so it is
            // the one budget input that varies with the machine the coverage pass happened to land
            // on — and a term nobody can see is a term nobody can check against what reruns cost.
            // Printed even at ZERO, because zero is a reading and not an absence: a suite that runs
            // its cases in parallel sums past its own wall and clamps here, and a suite that measured
            // no cases has no term to compute at all. Suppressing the line makes both of those
            // indistinguishable from a run that never reported the term — the one thing a term
            // printed so it can be checked must not be.
            var perTestWhy = coverage.CaseMs.Count == 0 ? " — no measured cases, so no term to derive"
                : sweep.PerTestMs > 0 ? ""
                    : " — clamped: the measured cases already sum past the wall (a suite running them in parallel)";
            ui.Note($"  budget    : + {sweep.PerTestMs:F2} ms/test of dispatch in the prediction "
                + $"(coverage pass: {baseline.SuiteWallMs:F0} ms wall over {coverage.CaseMs.Count} measured cases){perTestWhy}");
            // A suite that writes into its own output folder (#880): each warm worker gets a copy of its own, as every
            // cold one-shot and fresh worker always does, so what one process leaves there fails no other.
            if (FolderWritesLine() is { } writesLine)
            {
                ui.Note(writesLine);
            }
            var copyFailureSaid = false;
            if (CopyFailureLine() is { } failureLine)
            {
                ui.Note(failureLine);
                copyFailureSaid = true;
            }
            if (sweep.OverCeiling is { Count: > 0 } slow)
            {
                ui.Note($"  budget    : {slow.Count} test(s) measured too slow for the {plan.TimeoutSec}s --timeout ceiling "
                    + $"(slowest {slow[0].Ms / 1000:F1}s, {coverage.Names.NameOf(slow[0].Uid)}); the ceiling is raised to 2× "
                    + "their measured cost for the mutants they cover, so a slow test is not mistaken for a hang");
            }

            // The cold tail is the part of a run with the least to show for itself: N full-suite
            // subprocesses, no per-test progress, and — when one hangs — a wait measured in tens of
            // seconds while the mutant counter sits still. Say up front what it is going to cost, so a
            // slow tail reads as expected rather than as the hang it was reported as on Polly.
            if (cold.Count + warmFirst.Count > 0)
            {
                // Two shapes of tail, and the difference is worth saying: where a killed mutant stops at
                // its first failing test, the deadline is the worst case rather than the expected one.
                // Two ways to get there — our own cold worker, or a bare exec whose runner
                // accepts a fail-fast option — and only the worker also carries the stall guard.
                var viaWorker = TestHostRegistry.Info(effHost).ColdViaWorker;
                // The exec's fail-fast only applies where the bare exec is what runs: a ColdViaWorker
                // host launches our own worker instead, whatever the test directory happens to carry.
                var stops = viaWorker || TestHostRegistry.ColdExecBailArgs(testDir).Length > 0
                    ? "stops at first failure · "
                        + (viaWorker && coldBudget.StallMs > 0
                            ? $"{coldBudget.StallMs / 1000}s stall guard, "
                            : "")
                    : "";
                ui.Note($"  {cold.Count} cold full-suite run(s){(warmFirst.Count > 0 ? $", plus any of {warmFirst.Count} warm-first survivors" : "")}, up to {plan.ColdSlots} at a time as CPU and memory allow: ~{coldBudget.EstimatedRunMs / 1000.0:F1}s each" +
                        $" · {stops}{coldBudget.DeadlineMs / 1000}s deadline, {coldBudget.HardKillMs / 1000}s hard kill");
            }

            // The tests the warm time goes to (#573), last before the sweep so the live dashboard keeps it in view.
            if (WarmTimeShare.Note(sweep.TimeShareByClass(coverage), coverage.Names) is { } slowTests)
            {
                ui.Note(slowTests);
            }
            // And what memory holds the lanes to (#609), where it holds them down or could, with the class last run
            // found growing them.
            if (Memory.Note() is { } memoryNote)
            {
                ui.Note(memoryNote);
            }

            if (run is not null)
            {
                RunTrace.Event(run, "run.config",
                    RunTrace.Field("requested_host", plan.Host ?? "auto"),
                    RunTrace.Field("effective_host", baseline.WorkerHost ?? effHost),
                    RunTrace.Field("lanes", plan.Workers),
                    RunTrace.Field("lanes_target", Growth?.Target ?? plan.Workers),
                    RunTrace.Field("coverage_cpu_ms", baseline.SuiteCpu.TotalMilliseconds),
                    RunTrace.Field("coverage_worker_peak_bytes", baseline.WorkerPeakBytes),
                    RunTrace.Field("memory_limit_bytes", Memory.LimitBytes),
                    RunTrace.Field("memory_lane_bytes", Memory.LaneBytes),
                    RunTrace.Field("memory_cold_bytes", Memory.ColdBytes),
                    RunTrace.Field("memory_heaviest_class", Memory.Remembered?.Heaviest ?? ""),
                    RunTrace.Field("memory_lanes_requested", Memory.Requested),
                    RunTrace.Field("cold_slots", plan.ColdSlots),
                    RunTrace.Field("timeout_s", plan.TimeoutSec),
                    RunTrace.Field("per_test_ms", sweep.PerTestMs),
                    RunTrace.Field("suite_wall_ms", baseline.SuiteWallMs),
                    RunTrace.Field("cold_estimate_ms", coldBudget.EstimatedRunMs),
                    RunTrace.Field("cold_deadline_ms", coldBudget.DeadlineMs),
                    RunTrace.Field("cold_hard_kill_ms", coldBudget.HardKillMs),
                    RunTrace.Field("cold_stall_ms", coldBudget.StallMs),
                    RunTrace.Field("warm_mutants", warmCovered.Count),
                    RunTrace.Field("no_coverage_mutants", NoCoverage),
                    RunTrace.Field("reused_survivors", reuse?.Survivors ?? 0),
                    RunTrace.Field("reused_kills", reuse?.Kills ?? 0),
                    RunTrace.Field("reused_hangs", reuse?.Hangs ?? 0),
                    RunTrace.Field("cold_mutants", cold.Count),
                    RunTrace.Field("warm_first_mutants", warmFirst.Count),
                    RunTrace.Field("off_flow_mutants", offFlow.Count));
            }

            // The cold tail runs as many at once as memory lets it once the lanes drain, not as the CPU would.
            var coldAlone = Memory.ColdRunsAlone(plan.ColdSlots);
            var eta = new SweepEta(sweep.PredictedCosts(), cold.Count, coldBudget.EstimatedRunMs, coldAlone);
            ui.SweepStarted(warmCovered.Count, NoCoverage, cold.Count, coldBudget.HardKillMs, eta);
            // 4. Cold phase: launched NOW so the subprocesses (JIT + full-suite runs, seconds
            // each) overlap the warm phase instead of trailing it serially. They share nothing
            // with the warm pool but CPU, and ColdAdmission keeps that from becoming a false hang.
            // The sweep whose lanes cold admission makes room for: this one, then the audit's (#609). None between them,
            // which reserves every planned lane until the audit's start.
            var laneSweep = new StrongBox<WarmSweep?>(sweep);
            var coldAdmission = ColdAdmission.ForMachine(pool.Cpu, plan.Workers, Memory,
                () => laneSweep.Value?.Lanes ?? new LaneCount(0, 0));
            // A mutant a warm lane sent on from a fresh worker (#611, #683) says so: it isn't first-touch.
            Func<Mutant, string> route = m => VerdictReason.ColdRoute(m.MethodName == ".cctor", m.IsStaticInit,
                coverage.Map.TryGetValue(m.Id, out var u) && u.Contains(CoverageMap.Sentinel), m.IsLazyInit,
                freshInDoubt: sweep.KillRecheckCold.ContainsKey(m.Id), underTypeInit: TypeInitFirst.Contains(m.Id));
            var coldPhase = RunTrace.Phase(run, "cold");
            // A known killer is tried alone only where a cold run costs well over the fresh worker that tries it: about
            // three worker starts (its own, the unmutated check's share, the run), and a miss pays for both. Kevlar's cold
            // runs are ~22 s against 0.2 s starts and 71 of 72 hit; Cake's are 2 s against 0.26 s and half missed, so
            // trying there cost CPU the warm lanes needed.
            var freshPays = coldBudget.EstimatedRunMs >= KnownKillerPayoff * pool.FirstReadyMs;
            // The cold probe is held to a higher bar (ColdProbePlan.PayoffStarts): it spends more workers than a known
            // killer and misses more often, and every miss delays the cold run that decides.
            var probePays = coldBudget.EstimatedRunMs >= ColdProbePayoff * pool.FirstReadyMs;
            var aloneKillers = history is not null && freshPays
                ? history.AloneKillers()
                : new Dictionary<int, string[]>();
            // The tests that cover each declaring type, for the cold probe: a cold mutant's own coverage is usually only
            // "*", since static initialization runs before any test, but the tests that reach its type's members are the
            // ones likeliest to see what that initialization set up.
            var probeTests = ColdProbeEnabled && probePays
                ? Warm.Concat(cold)
                    .GroupBy(m => m.DeclaringType, StringComparer.Ordinal)
                    .ToDictionary(
                        g => g.Key,
                        g => g.SelectMany(m => coverage.Map.GetValueOrDefault(m.Id) ?? [])
                            .Where(u => u != CoverageMap.Sentinel)
                            .Distinct(StringComparer.Ordinal)
                            .ToArray(),
                        StringComparer.Ordinal)
                : null;
            // A survivor last run is likely one again, and the probe can only spend a worker to learn nothing about it.
            bool SurvivedLastRun(Mutant m) => history is not null && history.Keys.TryGetValue(m.Id, out var key)
                && history.File.Entries.TryGetValue(key, out var e) && e.Verdict == HistoryVerdict.Survived;

            // Which fresh-worker try a cold mutant gets, if any. Decided before the try waits for a probe slot, so a
            // mutant that gets none goes straight on to its cold run instead of queueing behind the probes.
            Func<Mutant, Activity?, Func<Task<FreshKill?>>?>? freshKill = aloneKillers.Count == 0 && probeTests is null
                ? null
                : (m, span) =>
                {
                    // A clean replay's fresh pass came here for the whole suite (#683): a test that kills it alone in a
                    // fresh worker, where nothing ran before it, isn't the question it was sent with.
                    if (sweep.CleanReplayCold.ContainsKey(m.Id))
                    {
                        span?.SetTag("probe", "clean-replay");
                        return null;
                    }
                    if (aloneKillers.TryGetValue(m.Id, out var uids))
                    {
                        return async () => await sweep.TryKnownKillerAsync(m, uids, span, coldBudget) is { } known
                            ? new FreshKill(known.Uid, known.Detail, "last run's killer")
                            : null;
                    }
                    if (probeTests is null)
                    {
                        return null;
                    }
                    if (SurvivedLastRun(m))
                    {
                        span?.SetTag("probe", "survived last run");
                        return null;
                    }
                    // A warm-first survivor already passed its covering tests; the probe would mostly
                    // rerun them to learn nothing, and its misses would shelve the probe for the rest.
                    if (warmFirstRouted.Contains(m.Id))
                    {
                        span?.SetTag("probe", "warm-first");
                        return null;
                    }
                    var typeTests = probeTests.GetValueOrDefault(m.DeclaringType) ?? [];
                    if (!sweep.ProbeOpen(typeTests, span))
                    {
                        return null;
                    }
                    return async () => await sweep.ProbeColdAsync(m, typeTests, span, coldBudget) is { } probed
                        ? new FreshKill(probed.Uid, probed.Detail, "a likely killer")
                        : null;
                };
            var coldTask = EndsPhase(RunColdPhaseAsync(coldQueue.Reader, ui, pool, effHost, tests, testDir, plan.Selection, baseline.Passed,
                plan.ColdSlots, coldAdmission, coldBudget, ledger, route, abort.Token, trace: coldPhase, freshKill: freshKill,
                uidOfPrinted: name => coverage.Names.ResolvePrinted(name) is [var only] ? only : null), coldPhase);

            var warmPhase = RunTrace.Phase(run, "warm");
            sweep.TracePhase = warmPhase;
            sweep.LaneCeilingBytes = Memory.LaneCeilingBytes;
            try
            {
                await sweep.RunAsync(
                    plan.Workers,
                    Growth is null ? null : Growth with { ColdRunsLive = () => coldAdmission.Active });
            }
            finally
            {
                coldQueue.Writer.Complete();
                warmPhase?.Stop();
                laneSweep.Value = null;
            }
            TWarm = sw.Elapsed;
            // The class that grew the lanes (#609), now measured; the history keeps it for the next run's sizing.
            if (sweep.Memory.Note() is { } laneMemory)
            {
                ui.Note(laneMemory);
            }

            // 4b. Isolation audit (#170): re-decide a slice of the warm verdicts in a second pass
            // whose lane composition differs, and diff. Runs before WarmPhaseDone so it still
            // overlaps the cold subprocesses. Its own cost is a separate phase row — folding it into
            // "warm" would misreport the per-mutant rate the warm lanes actually achieved.
            //
            // Warm-first mutants sit out the audit: the verdict a warm reading would be compared with
            // may be a cold run that replayed "*", or not decided yet, and neither says anything about
            // lane composition. So do the mutants a fresh read sent on to a cold run (#611, #683), for the same reason.
            var warmFirstIds = warmFirst.Select(m => m.Id).ToHashSet();
            (Audit, AuditRecycles) = await RunIsolationAuditAsync(
                pool,
                ui,
                coverage,
                warmCovered.Where(
                    m => !warmFirstIds.Contains(m.Id) && !sweep.KillRecheckCold.ContainsKey(m.Id)).ToList(),
                plan,
                baseline.SuiteWallMs,
                ledger,
                abort.Token,
                run,
                Memory.LaneCeilingBytes,
                laneSweep);
            TAudit = sw.Elapsed - TWarm;

            coldAdmission.WarmFinished();
            ui.WarmPhaseDone();
            var coldOutcome = await coldTask;
            ColdOutcome = coldOutcome;
            if (sweep.SurvivorRechecks > 0)
            {
                ui.Note($"  history   : {sweep.SurvivorRechecks} kill(s) of last run's survivors read again in a fresh worker; "
                    + $"{sweep.SurvivorKillsOverturned} survived there, a kill a lane's leftovers caused");
            }
            if (sweep.KillRechecks > 0)
            {
                ui.Note($"  history   : {sweep.KillRechecks} survivor(s) of last run's kills read again in a fresh worker; "
                    + $"{sweep.KillRechecksOverturned} killed there, a survivor a cache in the warm worker hid"
                    + (sweep.KillRechecksToCold > 0
                        ? $"; {sweep.KillRechecksToCold} failed there with nothing to vouch for the kill (a test that also fails "
                        + "alone with no mutant active, no named test, a timeout or no answer), so a cold full-suite run decides them"
                        : ""));
            }
            if (sweep.FirstTouchReads > 0)
            {
                ui.Note($"  1st-touch : {sweep.FirstTouchReads} survivor(s) among the first-touch mutants left warm read again "
                    + $"in a fresh worker with their file's tests ({sweep.FirstTouchReadsWidened} more than their own "
                    + $"covering tests); {sweep.FirstTouchReadKills} killed there"
                    + (sweep.FirstTouchReadToCold > 0
                        ? $", {sweep.FirstTouchReadToCold} with nothing to vouch for the kill, so a cold full-suite run decides them"
                        : "")
                    + (sweep.FirstTouchReadsVoided > 0
                        ? $"; {sweep.FirstTouchReadsVoided} voided, their file's tests failing in that order with no mutant active too"
                        : "")
                    + (sweep.FirstTouchReadNever > 0
                        ? $"; {sweep.FirstTouchReadNever} didn't run their own code there"
                        : "")
                    + "; the rest stay unverified");
            }
            if (sweep.UnreachedRechecks > 0)
            {
                ui.Note($"  unreached : {sweep.UnreachedRechecks} survivor(s) whose own code didn't run in their warm run "
                    + $"({sweep.UnreachedNever} in none of their tests, {sweep.UnreachedRechecks - sweep.UnreachedNever} in only "
                    + "some: a cache in the worker answered first) read again in a fresh worker; "
                    + $"{sweep.UnreachedOverturned} killed there"
                    + (sweep.UnreachedToCold > 0
                        ? $", {sweep.UnreachedToCold} with nothing to vouch for the kill, so a cold full-suite run decides them"
                        : "")
                    + (sweep.UnreachedFreshNever > 0 ? $"; {sweep.UnreachedFreshNever} didn't run it there either" : "")
                    + (sweep.UnreachedFreshNeverToCold > 0
                        ? $", {sweep.UnreachedFreshNeverToCold} of them passing, so a cold full-suite run decides them "
                        + "(their covering tests aren't the ones that reach it)"
                        : ""));
            }
            if (sweep.UnreachedFirstFreshToCold > 0)
            {
                ui.Note($"  unreached : {sweep.UnreachedFirstFreshToCold} survivor(s) whose own code didn't run in any of "
                    + "their tests in a fresh worker, so a cold full-suite run decides them (their covering tests aren't the "
                    + "ones that reach it)");
            }
            if (sweep.CleanReplays > 0)
            {
                ui.Note($"  replay    : {sweep.CleanReplays} kill(s) replayed their failing test with no mutant active in the "
                    + $"same worker ({sweep.CleanReplayMs / 1000.0:0.0}s of lane time)"
                    + (sweep.CleanReplayFails > 0
                        ? $"; {sweep.CleanReplayFails} failed there too, so the worker was replaced and the mutant re-decided "
                        + "in a fresh one"
                        + (sweep.CleanReplayOverturned > 0
                            ? $", where {sweep.CleanReplayOverturned} survived (kills an earlier mutant's leftovers caused)"
                            : "")
                        + (sweep.CleanReplaysToCold > 0
                            ? $"; {sweep.CleanReplaysToCold} passed every covering test there, which an earlier mutant's "
                            + "leftovers and state the mutant builds up over the whole suite both explain, so a cold full-suite "
                            + "run decides them"
                            : "")
                        : "")
                    + (sweep.CleanReplayRecycles > 0
                        ? $"; {sweep.CleanReplayRecycles} worker(s) replaced after a mutant left its own killer failing"
                        : "")
                    + (sweep.CleanReplayUnreplayable > 0
                        ? $"; {sweep.CleanReplayUnreplayable} test(s) failed run twice alone with no mutant active, so their "
                        + "kills were not replayed"
                        : ""));
            }
            if (sweep.CleanReplaysTrusted > 0)
            {
                ui.Note(
                    $"  history   : {sweep.CleanReplaysTrusted} kill(s) not replayed: the same test killed them last run");
            }
            if (sweep.KillsTrusted > 0)
            {
                ui.Note($"  history   : {sweep.KillsTrusted} kill(s) not read a second time in a fresh worker: the same test killed "
                    + "them last run");
            }
            if (sweep.KnownKills + sweep.KnownKillMisses > 0)
            {
                ui.Note($"  history   : {sweep.KnownKills} cold mutant(s) killed by last run's killer alone, without a full-suite run"
                    + (sweep.KnownKillMisses > 0 ? $"; {sweep.KnownKillMisses} not, so the suite decided them" : ""));
            }
            if (sweep.ProbeKills + sweep.ProbeMisses > 0)
            {
                ui.Note($"  cold probe: {sweep.ProbeKills} cold mutant(s) killed by a likely killer alone in a fresh worker, "
                    + "without a full-suite run"
                    + (sweep.ProbeMisses > 0 ? $"; {sweep.ProbeMisses} not, so the suite decided them" : "")
                    + (sweep.ProbeShelved > 0 ? $"; {sweep.ProbeShelved} not tried, since most tries had missed" : ""));
            }
            if (sweep.KnownKillersUntrusted > 0)
            {
                ui.Note($"  killers   : {sweep.KnownKillersUntrusted} test(s) fail alone with no mutant active, so their failures "
                    + "in a fresh worker decided nothing");
            }

            // 4c. Hard kills held back as no verdict (#858): every lane and cold run is done, so each is read alone.
            await RescoreHeldAloneAsync(
                sweep,
                pool,
                ui,
                coverage,
                plan,
                baseline.SuiteWallMs,
                ledger,
                abort.Token,
                run);

            // 4d. Kills taken as read with a failure a fresh worker later didn't repeat for another mutant.
            await RecheckSharedFailuresAsync(
                sweep,
                pool,
                ui,
                coverage,
                plan,
                baseline.SuiteWallMs,
                ledger,
                abort.Token,
                run);

            // 4e. Kills that name a snapshot file may be another process's doing. Everything that could
            // have collided has finished, so decide them again (see SnapshotFiles).
            await RecheckSnapshotKillsAsync(sweep, coldOutcome, pool, ui, coverage, plan, baseline.SuiteWallMs, baseline.Passed,
                effHost, tests, testDir, coldAdmission, coldBudget, ledger, route, sw.Elapsed, warmFirstIds,
                offFlow.Select(m => m.Id).ToHashSet(), warmCovered, cold, eta, coldAlone, abort.Token, run);
            if (SnapshotFiles.RecheckEnabled && SnapshotFiles.RemoveLeftovers(
                    SnapshotRoot,
                    SnapshotsBefore) is > 0 and var removed)
            {
                ui.Note($"  snapshots : removed {removed} .received. file(s) this run left beside the tests");
            }
            // A copy that first failed during the sweep (a cold one-shot's, a fresh worker's) is said once it is over.
            if (!copyFailureSaid && CopyFailureLine() is { } lateFailure)
            {
                ui.Note(lateFailure);
            }
            if (last)
            {
                sw.Stop();
            }
            await ui.SweepDone();
            SweepWall = sw.Elapsed - SweepStart;
        }

        /// <summary>The suite's verdicts, frozen. A warm-first mutant that passed warm went on to a cold full-suite run,
        /// whose verdict doesn't depend on the lane, and a reused warm-first verdict was decided the same way in the run it
        /// came from.</summary>
        public RunOutcome Outcome(IReadOnlyList<Mutant> catalog) => Ledger.Snapshot(catalog, LeftWarm());

        /// <summary>The first-touch mutants this suite's sweep left in a warm lane (#567), less any a cold run went on to
        /// decide.</summary>
        public HashSet<int> LeftWarm() => Swept
            ? FirstTouch.LeftWarm
                .Where(id => !KilledBefore.Contains(id) && !ColdOutcome.Ran.ContainsKey(id)
                    && !(Reuse?.Reused.Contains(id) == true && RouteOf.GetValueOrDefault(id) == HistoryRoute.WarmFirst))
                .ToHashSet()
            : [];

        /// <summary>What the history records of the run this suite's verdicts came from: target <paramref name="k"/>'s
        /// suite fingerprint and setup.</summary>
        public HistorySource SourceFor(int k) =>
            new(History!.Commit, VerdictEpoch.Engine, HistoryHost, SuiteNamesOf[k], Plan.TimeoutSec, Setups[k]);

        /// <summary>What the history records of the run this suite's verdict on <paramref name="m"/> came from: its
        /// target's source.</summary>
        public HistorySource SourceOf(Mutant m) => SourceFor(TargetIndexOf(Targets, m.Id));

        public void Dispose() => Pool?.Dispose();
    }

    /// <summary>Why the suites' builds can't make one run (ADR 0002); null when they can. Every suite that reaches a
    /// target must load the same build of it, one catalog compiled for one framework, since its mutants are scored once.
    /// Scoring each framework apart is #584's.</summary>
    private static string? SuitesBuildProblem(IReadOnlyList<RunPlan> plans, IReadOnlyList<BuildOutput> builds)
    {
        if (builds.Count < 2)
        {
            return null;
        }

        string Suite(int k) => Path.GetFileName(plans[k].TestsProject)!;

        string Dir(BuildOutput b) => PathCanon.Full(Path.GetDirectoryName(b.Tests)!);

        for (var k = 1; k < builds.Count; k++)
        {
            // Two test projects building into one directory: the later build replaced the earlier one's copy of the
            // target (and, with one assembly name, its tests), whatever the MVIDs read now.
            if (Enumerable.Range(0, k).FirstOrDefault(
                    j => PathCanon.Comparer.Equals(Dir(builds[j]), Dir(builds[k])),
                    -1)
                is var same and >= 0)
            {
                return $"{Suite(same)} and {Suite(k)} both build into {Dir(builds[k])}: the later build replaced what the "
                    + "earlier one's tests load. Give them their own output paths, or run them apart";
            }
        }

        // Each target, over the suites that reach it: the first of them is what the others must load.
        foreach (var project in builds.SelectMany(b => b.Parts).Select(p => p.Project).Distinct(PathCanon.Comparer))
        {
            var loading = builds
                .Select(
                    (b, k) => (K: k, Part: b.Parts.FirstOrDefault(p => PathCanon.Comparer.Equals(p.Project, project))))
                .Where(x => x.Part is not null)
                .ToList();
            if (loading.Count < 2)
            {
                continue;
            }

            var (j, firstPart) = loading[0];
            var first = firstPart!;
            var tf = RunHistory.TargetFrameworkOf(first.Loaded);
            var mvid = Mvid(first.Loaded);
            foreach (var (k, part) in loading.Skip(1))
            {
                var other = RunHistory.TargetFrameworkOf(part!.Loaded);
                if (!string.Equals(other, tf, StringComparison.OrdinalIgnoreCase))
                {
                    return $"{Suite(j)} loads {first.TargetFileName} built for {tf}, but {Suite(k)} loads it built for "
                        + $"{other}: a run scores one build of each target, and each test project loads the one its own "
                        + "reference picks, whatever --target-framework says. Make their references agree, or run the test projects apart";
                }
                // The same build of the target, not only the same catalog: each suite loads MSBuild's copy of one compile.
                if (mvid is not null && Mvid(part.Loaded) is { } other2 && other2 != mvid)
                {
                    return $"{Suite(k)} loads another build of {first.TargetFileName} than {Suite(j)}: one run scores one "
                        + "build of each target. Rerun, or run the test projects apart";
                }
                if (!SameCatalog(first.Catalog, part.Catalog))
                {
                    return $"{Suite(k)}'s build left {first.TargetFileName} with another mutant catalog than {Suite(j)}'s "
                        + $"({part.Catalog.Count} mutants, not {first.Catalog.Count}): its ids would name other "
                        + "mutants. Rerun";
                }
            }
        }
        return null;
    }

    /// <summary>An assembly's module version id, which a recompile changes; null when it can't be read.</summary>
    private static Guid? Mvid(string dll)
    {
        try
        {
            using var pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(dll));
            var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            return md.GetGuid(md.GetModuleDefinition().Mvid);
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool SameCatalog(IReadOnlyList<Mutant> a, IReadOnlyList<Mutant> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Id == p.Second.Id && p.First.Operator == p.Second.Operator
            && p.First.Location == p.Second.Location && p.First.Replacement == p.Second.Replacement
            && p.First.MemberHash == p.Second.MemberHash);

    /// <summary>The run's verdicts over several suites (ADR 0002): each mutant's merged from the suites that had a say
    /// on it (<see cref="SuiteVerdicts.Merge"/>), a kill naming its suite. <paramref name="suites"/> are those that
    /// took part.</summary>
    private static RunOutcome MergedOutcome(IReadOnlyList<SuiteRun> suites, IReadOnlyList<Mutant> catalog)
    {
        var verdicts = new Dictionary<int, Verdict>();
        foreach (var m in catalog)
        {
            // A mutant of a target only skipped suites reach was tested by none, as one no suite covers.
            verdicts[m.Id] = suites.Any(s => s.Reaches(m))
                ? SuiteVerdicts.Merge(
                    suites.Where(s => s.Considers(m)).Select(s => (s.Name, s.Ledger[m.Id])).ToList(),
                    named: true)
                : new Verdict(MutantStatus.NoCoverage, 0, null,
                    Reason: "no test project that reaches its target took part in the run");
        }
        // A survivor one suite left warm and another verified cold is verified (#682).
        return RunOutcome.From(catalog, verdicts, SuiteVerdicts.LeftWarm([.. suites.Select(s =>
        {
            var considered = catalog.Where(s.Considers).ToList();
            return (
                (IReadOnlySet<int>)s.LeftWarm(),
                (IReadOnlySet<int>)considered.Where(m => s.Ledger.StatusOf(m.Id) == MutantStatus.Survived)
                    .Select(m => m.Id).ToHashSet(),
                (IReadOnlySet<int>)considered.Where(m => SuiteVerdicts.IsKill(s.Ledger.StatusOf(m.Id)))
                    .Select(m => m.Id).ToHashSet());
        })]));
    }

    /// <summary>Each mutant's covering tests over every suite, each named with its suite (ADR 0002): two test assemblies
    /// can share a test id.</summary>
    private static Dictionary<int, string[]> MergedCoverage(IReadOnlyList<SuiteRun> suites)
    {
        var merged = new Dictionary<int, string[]>();
        foreach (var s in suites)
        {
            foreach (var (id, uids) in s.Coverage.Map)
            {
                merged[id] = [
                    .. merged.GetValueOrDefault(id) ?? [],
                    .. uids.Select(u => SuiteVerdicts.Named(s.Name, u))
                ];
            }
        }
        return merged;
    }

    /// <summary>What the run observed of each mutant over several suites, for the history (ADR 0002), and the suite whose
    /// view of it the entry records. A kill is its killing suite's. A survivor is every suite's that ran it: its covering
    /// key is theirs as one (<see cref="RunHistory.Decided"/>) and it names each of their setups, so it is reused only
    /// under the same set. A mutant a suite took from the history isn't observed, so its entry carries over.</summary>
    private static (Dictionary<ulong, (Mutant Mutant, HistoryEntry Entry)> Observed, Dictionary<ulong, SuiteRun> DecidedBy) MergeObserved(IReadOnlyList<SuiteRun> suites,
        IReadOnlyList<Dictionary<ulong, (Mutant Mutant, HistoryEntry Entry)>> observed, RunOutcome outcome)
    {
        var merged = new Dictionary<ulong, (Mutant, HistoryEntry)>();
        var decidedBy = new Dictionary<ulong, SuiteRun>();
        foreach (var key in observed.SelectMany(o => o.Keys).Distinct())
        {
            var m = observed.First(o => o.ContainsKey(key))[key].Mutant;
            var status = outcome.StatusOf(m);
            if (SuiteVerdicts.IsKill(status))
            {
                // The first suite to kill it is the only one: no later suite ran it.
                var k = Enumerable.Range(0, suites.Count).FirstOrDefault(
                    i => suites[i].Considers(m) && SuiteVerdicts.IsKill(suites[i].Ledger.StatusOf(m.Id)), -1);
                if (k < 0 || !observed[k].TryGetValue(key, out var kill))
                {
                    continue;
                }
                merged[key] = (m, kill.Entry with { Source = suites[k].SourceOf(m) });
                decidedBy[key] = suites[k];
            }
            else if (status == MutantStatus.Survived)
            {
                var by = Enumerable.Range(0, suites.Count)
                    .Where(i => suites[i].Considers(m) && suites[i].Ledger.StatusOf(m.Id) == MutantStatus.Survived)
                    .ToList();
                if (by.Count == 0 || by.Any(i => !observed[i].ContainsKey(key)))
                {
                    continue;
                }
                var first = by.MinBy(i => suites[i].SetupOf(m), StringComparer.Ordinal);
                var entry = observed[first][key].Entry;
                if (by.Count > 1)
                {
                    SuiteDecision Observed(int i)
                    {
                        var seen = observed[i][key].Entry;
                        return new SuiteDecision(seen.Covering ?? 0, seen.Route, suites[i].SuiteOf(m),
                            suites[i].SetupOf(m), suites[i].HistoryHost);
                    }

                    var decided = RunHistory.Decided(by.Select(Observed).ToList());
                    entry = entry with
                    {
                        Covering = decided.Covering,
                        Sources = by.Select(i => suites[i].SourceOf(m)).OrderBy(
                                src => src.Setup,
                                StringComparer.Ordinal)
                            .ToList(),
                    };
                }
                merged[key] = (m, entry with { Source = suites[first].SourceOf(m) });
                decidedBy[key] = suites[first];
            }
        }
        return (merged, decidedBy);
    }

    /// <summary>A line per suite of a run with several (ADR 0002): the mutants it decided, and its wall time, its
    /// coverage pass and its sweep. The run has one score; these say where it comes from.</summary>
    private static void ReportSuites(RunUi ui, IReadOnlyList<SuiteRun> suites, IReadOnlyList<Mutant> catalog)
    {
        var width = suites.Max(s => s.Name.Length);
        foreach (var s in suites)
        {
            var head = $"  suite     {s.Name.PadRight(width)}  ";
            if (s.Skipped is { } why)
            {
                ui.Report(head + $"skipped: {why}"
                    + (s.CoverWall > TimeSpan.Zero ? $" · {s.CoverWall.TotalSeconds:F1}s" : ""));
                continue;
            }
            if (!s.Swept)
            {
                ui.Report(head + "not swept: the run stopped before it");
                continue;
            }

            int killed = 0, survived = 0, pending = 0;
            foreach (var m in catalog.Where(m => !m.IsData && s.Considers(m) && s.Runs.Contains(m.Id)))
            {
                switch (s.Ledger.StatusOf(m.Id))
                {
                    case MutantStatus.Killed or MutantStatus.Timeout:
                        killed++;
                        break;
                    case MutantStatus.Survived:
                        survived++;
                        break;
                    case MutantStatus.Pending:
                        pending++;
                        break;
                }
            }
            ui.Report(head + $"{killed + survived + pending} mutants decided · {killed} killed · {survived} not killed here"
                + (pending > 0 ? $" · {pending} pending" : "")
                + $" · {(s.CoverWall + s.SweepWall).TotalSeconds:F1}s");
        }
    }

    /// <summary>The isolation audits of several suites as the run's one finding.</summary>
    private static IsolationAudit? CombinedAudit(IReadOnlyList<IsolationAudit?> audits) =>
        audits.OfType<IsolationAudit>().ToList() switch
        {
            [] => null,
            [var only] => only,
            var all => new IsolationAudit(all.Sum(a => a.Sampled), all.SelectMany(a => a.Divergences).ToList(),
                all.SelectMany(a => a.Flaky).ToList()),
        };
}
