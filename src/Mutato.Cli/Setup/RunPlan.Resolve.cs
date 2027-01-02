using Mutato.Cli.Build;
using Mutato.Cli.Coverage;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Presentation;
using Mutato.Cli.Records;
using Mutato.Cli.Scope;
using Mutato.Cli.Sweep;

namespace Mutato.Cli.Setup;

internal sealed partial record RunPlan
{
    // A config list as the comma-joined value its flag takes (--files, --test-class).
    private static string? Joined(string[]? values) => values is { Length: > 0 } ? string.Join(',', values) : null;

    /// <summary>The config as this run takes it. A recheck covers only a few files, so its reports stay in its own run
    /// folder: written where the config says, they would replace the whole run's.</summary>
    internal static MutationConfig ReadConfig(string? explicitPath, string cwd, RunReporter? run, out string? path)
    {
        var config = MutationConfig.Load(explicitPath, cwd, out path);
        if (run is { IsRecheck: true })
        {
            config.JsonReport = config.SarifReport = config.HtmlReport = null;
        }
        return config;
    }

    internal static RunPlan? Resolve(MutateOptions opts, TimeProvider time)
    {
        // --timeout default: the warm-phase per-mutant budget ceiling, in seconds.
        const int DefaultTimeoutSec = 10;

        // Config: .mutato/config.json (or config.jsonc), or --config <file>. CLI flags override it.
        var cwd = Directory.GetCurrentDirectory();
        SetupLog.Configure(RunUi.IsPlain(opts.Plain));
        var config = ReadConfig(opts.Config, cwd, RunReporter.Current, out var configPath);
        if (configPath is not null)
        {
            SetupLog.Fact(SetupFact.Config, $"  config: {Path.GetRelativePath(cwd, configPath)}",
                Path.GetRelativePath(cwd, configPath));
        }

        // A gate outside 0–100 can never pass (or never fail): refuse it before building
        // anything rather than fail a CI run an hour later for a typo.
        var thresholdBreak = opts.ThresholdBreak ?? config.Thresholds?.Break;
        if (thresholdBreak is < 0 or > 100)
        {
            SetupLog.Refuse($"threshold break must be a percentage between 0 and 100, got {thresholdBreak}");
            return null;
        }

        if (TimeoutRefusal(opts.Timeout ?? config.Timeout) is { } timeoutRefusal)
        {
            SetupLog.Refuse(timeoutRefusal);
            return null;
        }

        // A line range that can't name a line is refused before anything is built, as a bad flag is.
        if (FileSelector
                .Split(opts.Files ?? Joined(config.Files))
                .Select(f => f.Problem())
                .FirstOrDefault(p => p is not null)
            is { } rangeProblem)
        {
            SetupLog.Refuse($"mutato: {rangeProblem}");
            return null;
        }

        // A flag replaces the config's list, as a flag replaces any config value (ADR 0002).
        var projects = opts.Project ?? config.Projects;
        var project = projects?.FirstOrDefault();
        var tests = opts.Tests ?? config.TestAssembly;
        // The suites, in the order given: they are scored in it (ADR 0002). A flag replaces the config's list.
        IReadOnlyList<string>? testsProjects = opts.TestProject ?? config.TestProjects;
        var testsProject = testsProjects?.FirstOrDefault();
        bool suitesFound = false, targetsFound = false;
        // Said once the run settles its suites: one it leaves out before building has no place in the command to pin.
        ProjectPicker.Selection? pinned = null;

        // Zero-config first run: nothing specified anywhere → discover a target/test pair, or, where none stands out,
        // take what `mutato init --yes` would set up and say how to pin it.
        if (project is null && tests is null && testsProject is null)
        {
            if (ProjectPicker.ForRun(cwd, Out.Errors) is { } picked)
            {
                projects = [.. picked.Targets];
                project = projects[0];
                testsProjects = picked.Suites;
                testsProject = testsProjects[0];
                suitesFound = targetsFound = true;

                string Rel(IEnumerable<string> paths) => string.Join(
                    ", ",
                    paths.Select(p => Path.GetRelativePath(cwd, p)));

                SetupLog.Fact(SetupFact.Discovered,
                    $"  discovered: {Rel(projects)}  (tests: {Rel(testsProjects)})",
                    projects.Length == 1 && testsProjects.Count == 1
                        ? "target and tests discovered"
                        : $"{projects.Length} target(s) and {testsProjects.Count} test project(s) discovered");
                pinned = picked;
            }
        }
        // --test-project alone (e.g. the hooks package's /t:Mutate target): the target is
        // the test project's single non-test ProjectReference. Several suites each derive theirs (ADR 0002).
        else if (project is null && testsProject is not null
            && DerivedTargets(testsProjects!) is { } derived)
        {
            projects = [.. derived];
            project = derived[0];
            var from = string.Join(", ", testsProjects!.Select(Path.GetFileName));
            var found = string.Join(", ", derived.Select(t => Path.GetRelativePath(cwd, t)));
            SetupLog.Fact(SetupFact.Discovered,
                $"  target{(derived.Count > 1 ? "s" : "")}: {found} (from {from})",
                $"target{(derived.Count > 1 ? "s" : "")} found from {from}");
        }
        // Targets but no suites: every suite that reaches one of them and is named for one of them or references one
        // directly (ADR 0002), found in the checkout that holds the first.
        else if (project is not null && tests is null && testsProject is null)
        {
            var wanted = projects!.Select(PathCanon.Full).ToList();
            var root = HistoryStore.CheckoutRoot(Path.GetDirectoryName(wanted[0])!) ?? cwd;
            var found = ProjectDiscovery.SuitesFor(wanted, root);
            if (found.Count == 0)
            {
                SetupLog.Refuse($"no test project found for {string.Join(", ", wanted.Select(Path.GetFileName))}: none "
                    + $"under {root} reaches one and is named for it or references it directly. Pass --test-project");
                return null;
            }
            testsProjects = found;
            testsProject = found[0];
            suitesFound = true;
            var names = string.Join(", ", found.Select(Path.GetFileName));
            SetupLog.Fact(SetupFact.Discovered,
                $"  tests: {string.Join(", ", found.Select(t => Path.GetRelativePath(cwd, t)))} (found for "
                + $"{string.Join(", ", wanted.Select(Path.GetFileName))})",
                $"tests found: {names}");
        }

        if (project is null || (tests is null && testsProject is null))
        {
            SetupLog.Refuse(
                "no project/tests resolved — pass --project with --test-assembly/--test-project, add a "
              + ".mutato/config.json (or config.jsonc), or run `mutato init`. See `mutato --help`.");
            return null;
        }

        // Canonical (symlink-resolved) paths only from here down — see PathCanon.Full. Sorted by path, so a target's
        // place in the run, and with it its id base, doesn't move between runs of the same set (ADR 0002).
        var targets = projects!
            .Select(PathCanon.Full)
            .Distinct(PathCanon.Comparer)
            .Order(StringComparer.Ordinal)
            .ToList();
        foreach (var t in targets.Where(t => !File.Exists(t)))
        {
            // A target no flag and no config named was read from the test projects' references.
            var named = (opts.Project ?? config.Projects) is not null;
            SetupLog.Refuse(string.Join(
                Environment.NewLine + "  ",
                [
                    $"project not found: {t}",
                    .. ProjectDiscovery.WhyMissing(t, named ? null : testsProjects,
                        p => Path.GetRelativePath(cwd, p)),
                ]));
            return null;
        }
        project = targets[0];
        // Before BuildTooling, which writes into the first target's obj/mutato: nothing is touched for a run refused here.
        var suites = testsProjects?.Select(PathCanon.Full).Distinct(PathCanon.Comparer).ToList();
        if (((suites is { Count: > 1 } ? SeveralSuitesProblem(tests) : null)
                ?? (targets.Count > 1 ? SeveralTargetsProblem(tests, suites) : null)) is { } flagsProblem)
        {
            SetupLog.Refuse(flagsProblem);
            return null;
        }
        // A suite on an adapter that runs its tests out of process is refused by name before the build. One of
        // several suites discovery found is left out after its build instead, by its host gate, as any it can't run.
        if (!(suitesFound && suites is { Count: > 1 }))
        {
            foreach (var suite in suites ?? [])
            {
                if (ProjectDiscovery.OutOfProcessAdapter(suite) is { } adapter)
                {
                    SetupLog.Refuse(
                        string.Join(Environment.NewLine, TestHostRegistry.OutOfProcessRefusal(adapter, suite)));
                    return null;
                }
            }
        }
        // Which targets each suite tests (ADR 0002): those it reaches. A run's only pair is taken as given.
        IReadOnlyList<IReadOnlyList<string>>? reaches = null;
        if (suites is not null && (targets.Count > 1 || suites.Count > 1))
        {
            reaches = Reach(targets, suites);
            if (ReachProblem(targets, suites, reaches) is { } reachProblem)
            {
                SetupLog.Refuse(reachProblem);
                return null;
            }
        }
        if (targets.Count > 1
            && SharedHistoryProblem(targets, opts.NoHistory ? null : opts.History ?? config.History) is { } problem)
        {
            SetupLog.Refuse(problem);
            return null;
        }
        bool numericLiterals = opts.NumericLiterals || config.HasOperator(MutationConfig.NumericLiteralsOperator);
        bool dataDetail = opts.DataDetail || (config.DataDetail ?? false);
        IReadOnlySet<GatedOperator> gated = GatedOperators.All
            .Where(op => opts.Gated.Contains(op) || config.HasOperator(GatedOperators.Name(op)))
            .ToHashSet();
        bool includeGenerated = opts.IncludeGenerated || (config.IncludeGenerated ?? false);
        bool sharedOutput = opts.SharedOutput;
        if (sharedOutput)
        {
            // Say it out loud. The whole hazard of in-place emission is that it is INVISIBLE
            // afterwards — the mutated assembly is a valid build output that no later command
            // can distinguish, so the one moment we can warn is now.
            SetupLog.Urgent("  ! --shared-output: mutants will be written to this project's real obj/bin. "
                            + "They survive a later `dotnet build` (nothing marks them as stale) and a Debug "
                            + "pack/publish will ship them — rebuild or clean before packaging.");
        }
        var configuration = BuildTooling.ResolveConfiguration(opts.Configuration, config.Configuration);
        if (configuration != BuildTooling.DefaultConfiguration)
        {
            // Named only when it moved off the default: the same suite can be green in one
            // configuration and red in the other, so the output has to say which one ran.
            SetupLog.Fact(SetupFact.Configuration, $"  configuration: {configuration}", configuration);
        }
        var msbuildProperties = BuildTooling.ResolveBuildProperties(opts.MsbuildProperty, config.MsbuildProperties);
        if (msbuildProperties.Count > 0)
        {
            SetupLog.Line($"  msbuild      : {BuildTooling.FormatBuildProperties(msbuildProperties)}");
        }
        var bt = new BuildTooling(
            Path.GetDirectoryName(project)!,
            opts.Wrapper,
            RunUi.IsPlain(opts.Plain),
            time,
            sharedOutput,
            configuration,
            msbuildProperties);
        if (testsProject is not null)
        {
            testsProject = PathCanon.Full(testsProject);
            if (!File.Exists(testsProject))
            {
                SetupLog.Refuse($"tests project not found: {testsProject}");
                return null;
            }
        }

        // Several suites build for the TFM they share; found ones that can't run with the rest are left out before any
        // of them builds.
        string? testsTf = null;
        if (suites is { Count: > 1 } && tests is null)
        {
            if (SettleSuiteFrameworks(
                    bt,
                    targets,
                    suites,
                    reaches!,
                    suitesFound,
                    targetsFound,
                    opts.Tf ?? config.TargetFramework,
                    out var settleProblem) is not
                { } settled)
            {
                SetupLog.Refuse(settleProblem!);
                return null;
            }
            testsTf = settled.TestsTf;
            if (settled.Suites.Count < suites.Count)
            {
                (targets, suites, reaches) = (settled.Targets, settled.Suites, settled.Reaches);
                testsProject = suites[0];
                if (!PathCanon.Comparer.Equals(targets[0], project))
                {
                    // BuildTooling resolves the SDK from the first target's folder, and isolates the build there.
                    project = targets[0];
                    bt = new BuildTooling(
                        Path.GetDirectoryName(project)!,
                        opts.Wrapper,
                        RunUi.IsPlain(opts.Plain),
                        time,
                        sharedOutput,
                        configuration,
                        msbuildProperties);
                }
            }
        }
        if (pinned is not null && ProjectPicker.PinNote(cwd, pinned with { Targets = targets, Suites = suites! }) is
            { } pin)
        {
            SetupLog.Line(pin);
        }

        // --since: resolve the git scope up front so a bad ref fails here, before any build.
        var since = opts.Since ?? config.Since;
        GitScope? sinceScope = null;
        if (since == SinceAuto.Keyword)
        {
            (sinceScope, var picked) = SinceAuto.Resolve(Path.GetDirectoryName(project)!, SinceAuto.Job.Current());
            since = sinceScope?.SinceRef;
            SetupLog.Line($"  --since {SinceAuto.Keyword}: {picked}");
        }
        else if (since is not null)
        {
            sinceScope = GitScope.Compute(since, Path.GetDirectoryName(project)!);
        }

        var plan = new RunPlan(
            Config: config,
            Bt: bt,
            Project: project,
            Projects: targets,
            HistoryPaths: opts.NoHistory ? null : targets.Select(t => HistoryPathFor(t, targets.Count,
                opts.History is { } h ? Path.GetFullPath(h) : config.History)).ToList(),
            Tests: tests,
            TestsProject: testsProject,
            TestsProjects: testsProject is null ? null : suites is { Count: > 1 } ? suites : [testsProject],
            Reaches: suites is { Count: > 1 } ? reaches : null,
            SuiteTargets: null,
            Tf: opts.Tf ?? config.TargetFramework,
            Filter: opts.Filter ?? config.Filter,
            Files: opts.Files ?? Joined(config.Files),
            ExcludeFiles: opts.ExcludeFiles ?? Joined(config.ExcludeFiles),
            Since: since,
            SinceScope: sinceScope,
            // Each key on its own, CLI over config, so a repo's committed exclusion still applies under a CLI --test-class.
            Selection: TestSelection.From(
                opts.TestClass ?? Joined(config.TestClasses),
                opts.ExcludeTestClass ?? Joined(config.ExcludeTestClasses),
                opts.ExcludeTest ?? Joined(config.ExcludeTests),
                opts.ExcludeTestCategory ?? Joined(config.ExcludeTestCategories)),
            // "auto"/unset → let the worker auto-detect the host; an explicit value is passed through, in its
            // canonical spelling (tunit-runner reads as tunit).
            Host: (opts.Host ?? config.Host) is { } hv && hv != "auto" ? TestHostRegistry.Canonical(hv) : null,
            Workers: opts.Workers ?? config.Workers ?? CpuTopology.DefaultWorkers(),
            WorkersSet: (opts.Workers ?? config.Workers) is not null,
            // A worker count someone set also caps cold runs, since it may be protecting memory. Left to
            // the default, ColdAdmission is the brake: a hung run holds a slot without using any CPU, so
            // a slot per lane would queue later cold runs behind idle ones.
            ColdSlots: opts.Workers ?? config.Workers ?? Environment.ProcessorCount,
            AuditPercent: Math.Clamp(opts.Audit ?? config.AuditPercent ?? 0, 0, 100),
            // On by default, short of a slow suite (RecheckPolicy): without it, code reached
            // only from a static initializer runs once, unmutated, before any warm mutant is active,
            // and every mutant in it reads as a false survivor.
            Recheck: RecheckPolicy.Mode(opts.Recheck, opts.NoRecheck, config.Recheck),
            TimeoutSec: opts.Timeout ?? config.Timeout ?? DefaultTimeoutSec,
            NumericLiterals: numericLiterals,
            DataDetail: dataDetail,
            Gated: gated,
            IncludeGenerated: includeGenerated,
            Plain: opts.Plain,
            BaselineOnly: opts.BaselineOnly,
            Json: opts.Json ?? config.JsonReport,
            Sarif: opts.Sarif ?? config.SarifReport,
            Html: opts.Html ?? config.HtmlReport,
            NoHtml: opts.NoHtml,
            ThresholdBreak: thresholdBreak,
            // In the user's cache by default, shared by every worktree of the clone (HistoryStore).
            HistoryPath: opts.NoHistory ? null
                : HistoryPathFor(project, targets.Count, opts.History is { } h ? Path.GetFullPath(h) : config.History),
            Reuse: ReuseModeOf(opts.Reuse, opts.NoReuse, config.Reuse),
            AwaitGuard: !opts.NoAwaitGuard && (config.AwaitGuard ?? true),
            Precompile: !opts.NoPrecompile && (config.Precompile ?? true) && tests is null && !sharedOutput,
            Optimize: !opts.NoOptimize && (config.Optimize ?? true),
            SuitesFound: suitesFound,
            TargetsFound: targetsFound,
            TestsTf: testsTf)
        {
            Time = time,
        };

        // A set flag the target's front-end cannot act on must say so BEFORE anything
        // builds — the alternative is a run that reports success while the flag silently
        // did nothing.
        foreach (var target in targets.DistinctBy(InstrumentationRequest.FrontEndFor))
        {
            foreach (var flag in plan.Request(onlyAssembly: "").UnhonouredBy(
                InstrumentationRequest.FrontEndFor(target)))
            {
                SetupLog.Line(
                    $"  ! {flag} is not implemented by {BuildTooling.WrapperNameFor(target)} — the flag will have no effect on "
                    + (targets.Count > 1 ? $"{Path.GetFileName(target)}" : "this run"));
            }
        }

        return plan;
    }

    /// <summary>Why a --timeout (flag or config) can't run, or null when it can: a ceiling below the least budget a mutant
    /// gets leaves the scheduler no budget at all.</summary>
    internal static string? TimeoutRefusal(int? timeoutSec) => timeoutSec < SweepBudget.MinTimeoutSec
        ? $"timeout must be at least {SweepBudget.MinTimeoutSec} seconds (the least budget a mutant gets is 1.5 s), got {timeoutSec}"
        : null;

    /// <summary>The flags win over the config, and --no-reuse over --reuse: a run asked both ways takes the side that
    /// can't report a verdict it didn't observe.</summary>
    internal static ReuseMode ReuseModeOf(bool reuseFlag, bool noReuseFlag, bool? config) =>
        noReuseFlag ? ReuseMode.None
            : reuseFlag ? ReuseMode.Verdicts
                : config switch
                {
                    true => ReuseMode.Verdicts,
                    false => ReuseMode.None,
                    null => ReuseMode.Shortcuts,
                };

    /// <summary>
    /// What a run of several suites keeps when those at <paramref name="left"/> are left out: the other suites,
    /// and the targets they reach, each by its index. Null, with <paramref name="problem"/>, when no suite is left, or
    /// when a target the user named has none left: a target discovery found goes with its suites, a named one doesn't.
    /// <paramref name="reaches"/> is <see cref="Reach"/>'s.
    /// </summary>
    internal static (IReadOnlyList<int> Suites, IReadOnlyList<int> Targets)? Remaining(IReadOnlyList<string> targets,
        IReadOnlyList<string> suites, IReadOnlyList<IReadOnlyList<string>> reaches, IReadOnlySet<int> left,
        bool targetsFound, out string? problem)
    {
        static string Names(IEnumerable<string> paths) => string.Join(", ", paths.Select(Path.GetFileName));

        var kept = Enumerable.Range(0, suites.Count).Where(k => !left.Contains(k)).ToList();
        if (kept.Count == 0)
        {
            problem = $"no test project is left to run: {Names(suites)} {(suites.Count == 1 ? "was" : "were")} left out";
            return null;
        }
        var reached = kept.SelectMany(k => reaches[k]).ToHashSet(PathCanon.Comparer);
        var orphaned = targets.Where(t => !reached.Contains(t)).ToList();
        if (orphaned.Count > 0 && !targetsFound)
        {
            problem = $"{Names(orphaned)} {(orphaned.Count == 1 ? "has" : "have")} no test project left to run: pass "
                + "--test-project for the suites that test it";
            return null;
        }
        problem = null;
        return (kept, Enumerable.Range(0, targets.Count).Where(i => reached.Contains(targets[i])).ToList());
    }

    /// <summary>A run of several suites before any builds: the TFM they share (<see cref="TfmPolicy.SharedTestsTf"/>),
    /// and, where discovery found them, the run without those that can't run with the rest (<see
    /// cref="TfmPolicy.SettleFound"/>), each said in a line, as a failed build leaves one out. Null, with
    /// <paramref name="problem"/>, when <see cref="Remaining"/> leaves no run. <paramref name="requested"/>: the run's
    /// --tf, which the suites share when they all list it.</summary>
    private static (string? TestsTf, List<string> Targets, List<string> Suites, IReadOnlyList<IReadOnlyList<string>> Reaches)? SettleSuiteFrameworks(BuildTooling bt, List<string> targets, List<string> suites,
        IReadOnlyList<IReadOnlyList<string>> reaches, bool suitesFound, bool targetsFound, string? requested,
        out string? problem)
    {
        problem = null;
        // One evaluation each, a few at a time: the builds read them again from BuildTooling's memo.
        var tfms = new string[]?[suites.Count];
        Parallel.For(0, suites.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 },
            k => tfms[k] = bt.TryDetectTfms(suites[k]));
        if (!suitesFound)
        {
            return (TfmPolicy.SharedTestsTf([.. tfms.OfType<string[]>()], requested), targets, suites, reaches);
        }

        // The targets each references itself: one it reaches through another project gets that project's pick.
        var references = new List<IReadOnlyList<string>>();
        for (var k = 0; k < suites.Count; k++)
        {
            var reached = reaches[k];
            references.Add([.. ProjectDiscovery.ProjectRefs(suites[k])
                    .Select(PathCanon.Full)
                    .Where(r => reached.Contains(r, PathCanon.Comparer))]);
        }
        var settled = TfmPolicy.SettleFound(
            suites,
            tfms,
            references,
            bt.TryDetectTfms,
            ProjectDiscovery.PinnedTargetTf,
            requested);
        if (settled.Left.Count == 0)
        {
            return (settled.Shared, targets, suites, reaches);
        }
        foreach (var (k, why) in settled.Left)
        {
            SetupLog.Line($"  ! {Path.GetFileName(suites[k])} left out: {why}. Discovery found it; a suite named with "
                + "--test-project stops the run instead");
        }
        if (Remaining(targets, suites, reaches, settled.Left.Keys.ToHashSet(), targetsFound, out problem) is not
            { } kept)
        {
            return null;
        }
        if (kept.Targets.Count < targets.Count)
        {
            var gone = targets.Where((_, i) => !kept.Targets.Contains(i)).Select(Path.GetFileName).ToList();
            SetupLog.Line($"  ! {string.Join(", ", gone)} left out with {(settled.Left.Count == 1 ? "it" : "them")}: no "
                + $"other suite reaches {(gone.Count == 1 ? "it" : "them")}");
        }
        return (settled.Shared, [.. kept.Targets.Select(i => targets[i])], [.. kept.Suites.Select(k => suites[k])],
            [.. kept.Suites.Select(k => reaches[k])]);
    }

    /// <summary>
    /// Why a run can't take several targets, before anything builds (ADR 0002); null when it can. Each suite builds the
    /// targets it reaches in one pass through the wrapper; a prebuilt --tests stays single-target.
    /// </summary>
    internal static string? SeveralTargetsProblem(string? tests, IReadOnlyList<string>? testsProjects) =>
        testsProjects is not { Count: > 0 } || tests is not null
            ? "several targets are built in one pass through --test-project; --test-assembly takes one target"
            : null;

    /// <summary>
    /// Why a run can't take these several suites, before anything builds (ADR 0002); null when it can. Each is built
    /// through the wrapper: a prebuilt --tests stays single-suite.
    /// </summary>
    internal static string? SeveralSuitesProblem(string? tests) =>
        tests is not null
            ? "several test projects are built one after another through --test-project; --test-assembly takes one"
            : null;

    /// <summary>The targets each suite reaches (ADR 0002): those of <paramref name="targets"/> in its
    /// <c>ProjectReference</c> closure, read from the project files, in the run's order. A suite tests every target it
    /// reaches, and only those.</summary>
    internal static IReadOnlyList<IReadOnlyList<string>> Reach(IReadOnlyList<string> targets,
        IReadOnlyList<string> suites) =>
        suites.Select(s => ProjectDiscovery.ReferenceClosure([s]).Select(PathCanon.Full).ToHashSet(PathCanon.Comparer))
            .Select(closure => (IReadOnlyList<string>)targets.Where(closure.Contains).ToList())
            .ToList();

    /// <summary>Why the suites can't test these targets, before anything builds (ADR 0002); null when they can. A target
    /// no suite reaches would never be loaded, so every mutant in it would score no coverage, and a suite that reaches no
    /// target has nothing to test. <paramref name="reach"/> is <see cref="Reach"/>'s.</summary>
    internal static string? ReachProblem(IReadOnlyList<string> targets, IReadOnlyList<string> suites,
        IReadOnlyList<IReadOnlyList<string>> reach)
    {
        if (suites.FirstOrDefault(s => !File.Exists(s)) is { } missing)
        {
            return $"tests project not found: {missing}";
        }

        static string Names(IEnumerable<string> paths) => string.Join(", ", paths.Select(Path.GetFileName));

        var reached = reach.SelectMany(r => r).ToHashSet(PathCanon.Comparer);
        if (targets.Where(t => !reached.Contains(t)).ToList() is { Count: > 0 } unreached)
        {
            return (suites.Count == 1
                ? $"{Path.GetFileName(suites[0])} doesn't reference {Names(unreached)}"
                : $"none of {Names(suites)} references {Names(unreached)}")
                + ", directly or through another project: its tests can't load a target it doesn't reach";
        }
        var idle = suites.Where((_, k) => reach[k].Count == 0).ToList();
        return idle.Count == 0
            ? null
            : $"{Names(idle)} {(idle.Count == 1 ? "doesn't" : "don't")} reference "
                + (targets.Count == 1 ? Path.GetFileName(targets[0]) : $"any of {Names(targets)}")
                + ", directly or through another project: a suite can't test a target it doesn't reach";
    }

    /// <summary>The targets the suites name, given none (ADR 0002): each suite's own
    /// (<see cref="ProjectDiscovery.TargetForTests"/>), once each, in the order the suites give them. Null when a suite
    /// derives none, which the run then refuses as having no project.</summary>
    private static IReadOnlyList<string>? DerivedTargets(IReadOnlyList<string> testsProjects)
    {
        var derived = testsProjects.Select(t => ProjectDiscovery.TargetForTests(Path.GetFullPath(t))).ToList();
        return derived.Any(d => d is null)
            ? null
            : derived.Select(d => PathCanon.Full(d!)).Distinct(PathCanon.Comparer).ToList();
    }

    /// <summary>Why several targets can't each take a file named after <paramref name="explicitHistory"/> (--history,
    /// or the config's): two of them share a project name, so <see cref="HistoryPathFor"/> would give both one file.
    /// Null when they can, or when the history is in its default place, which is unique per project.</summary>
    internal static string? SharedHistoryProblem(IReadOnlyList<string> targets, string? explicitHistory) =>
        explicitHistory is not null
        && targets.GroupBy(t => Path.GetFileNameWithoutExtension(t), PathCanon.Comparer)
            .FirstOrDefault(g => g.Count() > 1) is { } same
            ? $"two targets are both named {same.Key}, so they'd share one --history file "
                + $"({explicitHistory}.{same.Key}.bin); leave --history out, and each keeps its own in the user's cache"
            : null;

    /// <summary>A target's run history file: <paramref name="explicitPath"/> (--history, or the config's) as it is for
    /// a run's only target, and as <c>&lt;file&gt;.&lt;target&gt;.bin</c> for each of several, since every target keeps
    /// its own (ADR 0002); otherwise the default in the user's cache, shared by every worktree of the clone.</summary>
    internal static string HistoryPathFor(string project, int targetCount, string? explicitPath) =>
        explicitPath is null ? HistoryStore.DefaultPath(project)
            : targetCount == 1 ? explicitPath
                : $"{explicitPath}.{Path.GetFileNameWithoutExtension(project)}.bin";
}
