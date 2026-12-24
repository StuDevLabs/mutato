using System.Diagnostics;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Setup;

namespace Mutato.Cli.Build;

/// <summary>One suite's instrumented build: the single pass through the compiler wrapper (--test-project), or the
/// two-step instrument-and-swap of a prebuilt --test-assembly.</summary>
internal static class SuiteBuild
{
    // Build + instrument. Cooperative hooks are the TEST AUTHOR's opt-in: reference
    // the optional Mutato.Testing library and flow MutationTesting.CancellationToken /
    // call MutationTesting.DeclareOperationSize (or MutationTimeGuard.Wrap for
    // TimeProviders) from your own test adapters — inert under a normal test run.
    /// <param name="suite">Which of the run's suites <paramref name="plan"/> builds (ADR 0002): the first draws the
    /// run's identity card, a later one says its build in a line.</param>
    internal static BuildOutput? Run(RunPlan plan, int suite = 0) =>
        plan.TestsProject is not null
            ? BuildSinglePass(plan, suite)
            : BuildTwoStep(plan);

    // SINGLE PASS (--test-project): build the TEST project
    // through csc-mutato. MSBuild flows CscToolPath down to project references, so the
    // wrapper sees the whole graph; MUTATO_ONLY makes it mutate exactly the target's
    // compilation and pass every other one through to the real csc verbatim. One
    // build, the target compiles ONCE (instrumented), and MSBuild's own copy-local
    // step lands it in the test dir — no second build, no dll swap. The target's
    // compile is forced by deleting its obj-level assembly (everything else stays
    // incremental; dependents skip when the deterministic ref assembly is unchanged).
    private static BuildOutput? BuildSinglePass(RunPlan plan, int suite = 0)
    {
        var (bt, testsProject) = (plan.Bt, plan.TestsProject!);
        var projects = plan.SuiteTargets ?? plan.Projects;
        // Every project's frameworks at once, with what ReadBesideFrameworks allows read beside them.
        // The test project's TargetPath is read with testsTf set in ReadPropsWithTestsAhead, because
        // the build passes -f testsTf and Directory.Build.props can condition AssemblyName/TargetPath
        // on $(TargetFramework).
        bt.ReadTfmsAhead([
            (testsProject, []),
            .. projects.Select(p => (p, ReadBesideFrameworks(testsProject, p))),
        ]);
        var testsTfms = bt.DetectTfms(testsProject);
        if (TfmPolicy.FrameworkOnlyTests(testsTfms, Path.GetFileName(testsProject)) is { } frameworkOnly)
        {
            SetupLog.Refuse(frameworkOnly);
            return null;
        }
        var (testsTf, testsTfNote) = TfmPolicy.TestsTf(
            testsTfms,
            plan.Tf,
            plan.TestsTf,
            Path.GetFileName(testsProject));
        if (testsTfNote is not null)
        {
            SetupLog.Line(testsTfNote);
        }
        SinglePassTarget.ReadPropsWithTestsAhead(plan, projects, testsProject, testsTf);
        var tests = bt.GetProp(testsProject, testsTf, "TargetPath"); // resolvable pre-build
        var frameworks = SinglePassTarget.PickFrameworks(plan, projects, testsProject, testsTf, tests);
        var targets = new List<SinglePassTarget>();
        for (var k = 0; k < projects.Count; k++)
        {
            if (SinglePassTarget.Prepare(plan, projects[k], testsProject, testsTf, tests,
                    k < frameworks.Count ? frameworks[k] : null) is not { } target)
            {
                return null;
            }
            targets.Add(target);
        }
        if (targets.GroupBy(t => t.TargetFileName, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1)
            is { } same)
        {
            SetupLog.Refuse($"{string.Join(" and ", same.Select(t => Path.GetFileName(t.Project)))} both build "
                + $"{same.Key}: the build tells its targets apart by file name");
            return null;
        }
        // Only now, once the run is known to go ahead: a refused run leaves every cache and obj assembly as it was.
        foreach (var t in targets)
        {
            t.ForceIfStale();
        }
        ForgetFormerTargets(bt, testsProject, plan.Projects);

        var display = DisplayName(targets.Select(t => t.TargetFileName).ToList());
        var starting = $"  single-pass: building {Path.GetFileName(testsProject)} ({testsTf}) + instrumented "
            + string.Join(", ", targets.Select(t => $"{t.TargetFileName} ({t.Tf})"))
            + $" via {string.Join(" + ", targets.Select(t => BuildTooling.WrapperNameFor(t.Project)).Distinct())} …";
        if (suite == 0)
        {
            // The run's identity card names every target of the run, of which this suite may build only some.
            var runTargets = plan.Projects.Count == targets.Count
                ? display
                : $"{targets[0].TargetFileName} + {plan.Projects.Count - 1}";
            SetupLog.BuildStarting(starting, plan.Identity(runTargets, targets[0].Tf,
                DisplayName((plan.TestsProjects ?? [testsProject]).Select(Path.GetFileName).ToList()!), testsTf));
        }
        else
        {
            // One identity card per run: a later suite's build is a line under it (ADR 0002).
            SetupLog.Line(starting);
        }
        var buildBegan = plan.Time.GetTimestamp();
        foreach (var t in targets)
        {
            t.CatalogBefore = File.Exists(t.CatalogPath) ? File.GetLastWriteTimeUtc(t.CatalogPath) : default;
            t.BuildStarted = plan.Time.GetUtcNow().UtcDateTime;
            TargetCompiles.Reset(t.CatalogPath);
        }
        var wrapAssemblies = targets.Select(t => t.TargetFileName).ToList();
        bt.BuildViaWrapper(testsProject, testsTf, TargetList(targets).ToEnvironment(), noIncremental: false,
            wrapAssemblies: wrapAssemblies);
        // The assembly the tests load is each target's copy in their output directory; its framework decides which
        // compile the catalog has to come from.
        var testDir = Path.GetDirectoryName(tests)!;
        var compiles = targets.ToDictionary(t => t, t => BuildTooling.TakeCompiles(t.CatalogPath));
        var rebuild = new List<SinglePassTarget>();
        foreach (var t in targets)
        {
            if (TargetCompiles.RebuildFor(compiles[t], RunHistory.TargetFrameworkOf(t.LoadedIn(testDir)),
                    HasCatalog(t.CatalogPath)) is { } built)
            {
                // The filter passed through the compile the tests load: an explicit --tf naming a framework they don't
                // load, or a source edit after such a run, while the reused stamp still names the --tf.
                // Instrument the build the tests load, and let the mismatch line below name it.
                SetupLog.Line(
                    $"  the tests' build compiles {t.TargetFileName} for {built}, not {t.Tf}: instrumenting that build");
                t.Request = t.Request with { OnlyTargetFramework = built };
                ForceTargetCompile(t.ObjDll, t.Tf, t.Tfms);
                rebuild.Add(t);
            }
        }
        if (rebuild.Count > 0)
        {
            bt.BuildViaWrapper(testsProject, testsTf, TargetList(targets).ToEnvironment(), noIncremental: false,
                wrapAssemblies: wrapAssemblies);
            foreach (var t in rebuild)
            {
                compiles[t] = BuildTooling.TakeCompiles(t.CatalogPath);
            }
        }

        var catalogs = new List<IReadOnlyList<Mutant>>();
        foreach (var t in targets)
        {
            if (t.Finish(compiles[t], testDir, plan.Tf, plan.Bt.RecoverySaid) is not { } catalog)
            {
                return null;
            }
            catalogs.Add(catalog);
        }
        var upToDate = targets.All(t => t.UpToDate);
        var wrappers = string.Join(" + ", targets.Select(t => BuildTooling.WrapperNameFor(t.Project)).Distinct());
        // A target an earlier suite's build compiled is up to date here (ADR 0002): said, since it compiles once a run.
        var reusedTargets = targets.Count > 1 && !upToDate && targets.Any(t => t.UpToDate)
            ? $" ({string.Join(", ", targets.Where(t => t.UpToDate).Select(t => t.TargetFileName))} up to date)"
            : "";
        var builtLine = upToDate
            ? $"  build up-to-date in {plan.Time.GetElapsedTime(buildBegan).TotalSeconds:F1}s — reused instrumented {display} + mutant catalog -> {Path.GetFileName(tests)}"
            : $"  built + instrumented in {plan.Time.GetElapsedTime(buildBegan).TotalSeconds:F1}s -> {Path.GetFileName(tests)}{reusedTargets}";
        if (suite > 0)
        {
            // The prepare card's build row is the first suite's; a later suite's build is a line, like its start.
            SetupLog.Line(builtLine);
        }
        else
        {
            SetupLog.Fact(SetupFact.Build, builtLine,
                upToDate
                    ? $"up to date · reused instrumented {RunCards.Esc(display)} and its mutant catalog [{RunCards.Faint}]· {plan.Time.GetElapsedTime(buildBegan).TotalSeconds:F1}s[/]"
                    : $"built + instrumented {RunCards.Esc(display)} via {wrappers} [{RunCards.Faint}]· {plan.Time.GetElapsedTime(buildBegan).TotalSeconds:F1}s[/]");
        }
        tests = Path.GetFullPath(tests);
        if (!File.Exists(tests))
        {
            SetupLog.Refuse($"tests not found: {tests}");
            return null;
        }

        return new BuildOutput(tests,
            targets.Select((t, k) => new BuiltPart(t.Project, t.TargetFileName, catalogs[k], t.LoadedIn(testDir),
                t.Recovery, t.Generated, t.Declared)).ToList());
    }

    /// <summary>What a single-pass target's framework read also reads, for a single-framework target to use in place of
    /// reading it again for that framework. The tests' build compiles the target as a reference with no framework set,
    /// as that read does, unless their reference pins one (<see cref="ProjectDiscovery.PinnedTargetTf"/>): then nothing,
    /// so the target's properties are read for the framework the build sets.</summary>
    internal static string[] ReadBesideFrameworks(string testsProject, string project) =>
        ProjectDiscovery.PinnedTargetTf(testsProject, project) is null ? SinglePassTarget.Props : [];

    /// <summary>The targets as the run names them: the only one, or the first and how many more.</summary>
    internal static string DisplayName(IReadOnlyList<string> targetFileNames) =>
        targetFileNames.Count == 1 ? targetFileNames[0] : $"{targetFileNames[0]} + {targetFileNames.Count - 1}";

    /// <summary>Why a single-pass build left no catalog for <paramref name="project"/> (no bail, nothing competing): a
    /// build that couldn't route its compile through the wrapper (<paramref name="notWrapped"/>, why) compiled it plain;
    /// a build that compiled it (<paramref name="compiled"/>, its assembly) had the wrapper die before it wrote one, or
    /// say nothing, so the line names the <paramref name="catalog"/> it
    /// looked for; a suite that doesn't reference it as a project never compiles it, as a package consumer doesn't;
    /// one that does had the compile skipped as up to date.</summary>
    internal static string NoCatalogReason(string targetFileName, string project, string testsProject,
        string? compiled = null, string? catalog = null, string? notWrapped = null) =>
        notWrapped is not null
            ? $"single-pass build produced no mutant catalog for {targetFileName} at {catalog}: the build couldn't route "
                + $"its compile through {BuildTooling.WrapperNameFor(project)}, so it compiled plain — {notWrapped}"
            : compiled is not null
                ? $"single-pass build compiled {targetFileName} ({compiled}) but no mutant catalog appeared at {catalog}: "
                    + $"{BuildTooling.WrapperNameFor(project)} failed without saying why. Set MUTATO_LOG=<file> and rerun to "
                    + "keep its log, and please report it"
                : ProjectDiscovery.ReferenceClosure([testsProject], built: true).Contains(Path.GetFullPath(project))
                    ? $"single-pass build produced no mutant catalog for {targetFileName} — the target's compile was skipped "
                        + "as up-to-date (obj assembly not deletable?); rerun or use --test-assembly <dll>"
                    : $"single-pass build produced no mutant catalog for {targetFileName}: {Path.GetFileName(testsProject)} "
                        + $"doesn't reference {Path.GetFileName(project)} as a project, so its build never compiles it (a package "
                        + "reference builds nothing to instrument); pass --test-project for a test project that references it";

    /// <summary>One target of a single-pass build: what its instrument cache and compile need before the build, and the
    /// checks its catalog must pass after it.</summary>
    private sealed class SinglePassTarget
    {
        public required string Project
        {
            get; init;
        }
        public required string TestsProject
        {
            get; init;
        }
        public required string Tf
        {
            get; init;
        }
        public required string[] Tfms
        {
            get; init;
        }
        public required string TargetFileName
        {
            get; init;
        }
        public required string ObjDll
        {
            get; init;
        }
        public required InstrumentCache Cache
        {
            get; init;
        }
        public required InstrumentationRequest Request
        {
            get; set;
        }
        public DateTime CatalogBefore
        {
            get; set;
        }
        /// <summary>When the build that compiles this target began: an obj assembly written since is this build's.</summary>
        public DateTime BuildStarted
        {
            get; set;
        }
        /// <summary>Why the build can't route this target's compile through its wrapper, or null when it can.</summary>
        public string? NotWrapped
        {
            get; init;
        }
        public InstrumentationRecovery? Recovery
        {
            get; private set;
        }
        /// <summary>What the compile skipped as generated, once <see cref="Finish"/> has read it.</summary>
        public GeneratedSkip Generated
        {
            get; private set;
        } = new([], 0);
        /// <summary>What the compile declared, once <see cref="Finish"/> has read it.</summary>
        public DeclaredCode? Declared
        {
            get; private set;
        }
        public bool UpToDate
        {
            get; private set;
        }

        public string CatalogPath => Cache.CatalogPath;

        public string LoadedIn(string testDir) => Path.Combine(testDir, TargetFileName);

        // Stamp matches (engine + mutation flags unchanged since the persisted catalog was written) -> leave the
        // target's compile to MSBuild's own up-to-date check: an unchanged target skips Csc and this run reuses the
        // instrumented obj assembly and the catalog; a source edit recompiles through the wrapper, which rewrites both.
        // Stamp differs -> force the target's Csc by deleting its obj assembly. Instrument only the compile
        // for tf: the tests' graph can compile the target again for another framework, and that compile would
        // overwrite the catalog. Keyed on the moniker each compile carries.
        public static SinglePassTarget? Prepare(RunPlan plan, string project, string testsProject, string testsTf,
            string tests, Framework? picked)
        {
            var bt = plan.Bt;
            var (targetTfms, tf) = picked ?? PickFramework(plan, project, testsProject, testsTf, tests);
            if (TfmPolicy.UnsupportedTarget(tf, Path.GetFileName(project)) is { } unsupported)
            {
                SetupLog.Refuse(unsupported);
                return null;
            }
            var props = bt.GetProps(project, tf, Props);
            var targetFileName = props[0];
            if (targetFileName.Length == 0)
            {
                SetupLog.Refuse($"could not resolve TargetFileName for {project} ({tf})");
                return null;
            }
            // MSBuild path properties can mix separators (e.g. "obj\Debug/net10.0/") — normalize.
            var objDll = Path.Combine(props[2], props[1].Replace('\\', Path.DirectorySeparatorChar), targetFileName);
            var request = plan.Request(targetFileName, props[3]);
            var cache = bt.CreateCache(project, tf, request, objDll);
            return new SinglePassTarget
            {
                Project = project,
                TestsProject = testsProject,
                Tf = tf,
                Tfms = targetTfms,
                TargetFileName = targetFileName,
                ObjDll = objDll,
                Cache = cache,
                Request = request with { CatalogPath = cache.CatalogPath },
                NotWrapped = bt.NotWrappedWhy(project),
            };
        }

        internal static readonly string[] Props =
            ["TargetFileName", "IntermediateOutputPath", "MSBuildProjectDirectory", "TargetFrameworkMoniker"];

        /// <summary>A target's frameworks and the one its build is for.</summary>
        public sealed record Framework(string[] Tfms, string Tf);

        static Framework PickFramework(RunPlan plan, string project, string testsProject, string testsTf, string tests)
        {
            var targetTfms = plan.Bt.DetectTfms(project, ReadBesideFrameworks(testsProject, project));
            var pinned = ProjectDiscovery.PinnedTargetTf(testsProject, project);
            return new(targetTfms, TfmPolicy.Resolve(targetTfms, plan.Tf, tests, pinned, testsTf));
        }

        /// <summary>Starts the test project's TargetPath read alongside each target's framework-specific
        /// property read in one parallel round, using <paramref name="testsTf"/> to predict the negotiated target
        /// framework before TargetPath is known.</summary>
        public static void ReadPropsWithTestsAhead(RunPlan plan, IReadOnlyList<string> projects, string testsProject,
            string testsTf)
        {
            var reads = new List<(string Proj, string? Tf, string[] Names)>
            {
                (testsProject, testsTf, ["TargetPath"]),
            };
            foreach (var project in projects)
            {
                try
                {
                    var targetTfms = plan.Bt.DetectTfms(project, ReadBesideFrameworks(testsProject, project));
                    var pinned = ProjectDiscovery.PinnedTargetTf(testsProject, project);
                    var tf = TfmPolicy.Resolve(targetTfms, plan.Tf, testsDll: null, pinned, testsTf, quiet: true);
                    if (TfmPolicy.UnsupportedTarget(tf, Path.GetFileName(project)) is not null)
                    {
                        break;
                    }
                    reads.Add((project, tf, Props));
                }
                catch (Exception)
                {
                    break;
                }
            }
            plan.Bt.ReadPropsAhead(reads);
        }

        /// <summary>Each target's framework, up to the first that <see cref="Prepare"/> would stop on, with the
        /// targets' reads for them started at once. <see cref="Prepare"/> meets that one, and says why, in its turn.
        /// </summary>
        public static List<Framework> PickFrameworks(RunPlan plan, IReadOnlyList<string> projects, string testsProject,
            string testsTf, string tests)
        {
            var picked = new List<Framework>();
            foreach (var project in projects)
            {
                Framework framework;
                try
                {
                    framework = PickFramework(plan, project, testsProject, testsTf, tests);
                }
                catch (Exception)
                {
                    break;
                }
                if (TfmPolicy.UnsupportedTarget(framework.Tf, Path.GetFileName(project)) is not null)
                {
                    break;
                }
                picked.Add(framework);
            }
            plan.Bt.ReadPropsAhead(picked.Select((f, k) => (projects[k], (string?)f.Tf, Props)));
            return picked;
        }

        /// <summary>Before the build, once every target is prepared and none refused: a stale cache is invalidated and the
        /// target's compile forced, in every TFM, since the tests' build compiles the TFM they reference, which needn't
        /// be the one --tf names.</summary>
        public void ForceIfStale()
        {
            if (Cache.CanReuse)
            {
                return;
            }

            Cache.Invalidate();
            var forced = ForceTargetCompile(ObjDll, Tf, Tfms);
            skipSuspected = forced == 0 && UpToDateSkipPlausible(ObjDll, Tf);
        }

        // Nothing to delete, beside an earlier build's outputs: MSBuild might skip the target's compile. Only the build
        // can say whether it did, so Finish warns, if it didn't compile the target.
        bool skipSuspected;

        /// <summary>The target's catalog once the build is done, or null after saying why it can't be trusted.</summary>
        /// <param name="said">The instrumentation records the run has said (<see cref="BuildTooling.RecoverySaid"/>).
        /// </param>
        public IReadOnlyList<Mutant>? Finish(IReadOnlyList<TargetCompile> compiles, string testDir, string? explicitTf,
            ISet<string> said)
        {
            var catFile = CatalogPath;
            var compiled = compiles.Count > 0 || WrapperRanSince(catFile, CatalogBefore, BuildStarted);
            if (ObjMissingWarning(ObjDll, skipSuspected, compiled) is { } warning)
            {
                SetupLog.Line(warning);
            }
            if (!compiled && ObjAssembliesOfEveryTfm(ObjDll, Tf, Tfms).Any(Cache.CompiledSinceStamp))
            {
                // The target compiled, the wrapper recorded nothing and the catalog wasn't rewritten: it passed the
                // compile through (an unreadable target list), so the assembly is plain and the catalog the stamp vouches
                // for describes the sources before. A rewritten catalog is an instrumented compile: fsc-mutato keeps no
                // compile ledger. Every framework's assembly, not only --tf's: the catalog may describe the one the tests
                // load.
                SetupLog.Refuse($"{TargetFileName} compiled without being instrumented, so its mutant catalog describes "
                    + "an earlier build; rerun");
                Cache.Invalidate();
                return null;
            }
            if (BuildTooling.Competing(compiles, TargetFileName) is { } competing)
            {
                SetupLog.Refuse(competing);
                // The compiles overwrote the catalog a committed stamp may still vouch for: an unchanged next run would
                // reuse it without compiling, and with no ledger to catch it.
                Cache.Invalidate();
                return null;
            }
            Generated = BuildTooling.ReportSkippedSources(catFile, TargetFileName, Cache.Persisted);
            Declared = BuildTooling.ReadDeclared(catFile, Cache.Persisted);
            Recovery = BuildTooling.ReportRecovery(catFile, Cache.Persisted, said, (Project, Tf));
            if (Recovery is { Bailed: true } bailed)
            {
                // A bail leaves no catalog, as does a compile MSBuild skipped as up to date: the recovery record tells
                // the two apart.
                SetupLog.Refuse(BuildTooling.Bailed(bailed));
                return null;
            }
            if (!HasCatalog(catFile))
            {
                SetupLog.Refuse(NoCatalogReason(TargetFileName, Project, TestsProject,
                    CompiledSince(ObjDll, BuildStarted), catFile, NotWrapped));
                return null;
            }
            // The last word, reused catalogs included: the catalog must describe the build the tests load.
            var loaded = RunHistory.TargetFrameworkOf(LoadedIn(testDir));
            if (CatalogFrameworkMismatch(TargetCompiles.CatalogFramework(catFile), loaded) is { } mismatch)
            {
                SetupLog.Refuse($"the mutant catalog describes {TargetFileName} built for {mismatch.Catalog}, but the "
                    + $"tests load it built for {mismatch.Loaded}: its verdicts would land on the wrong mutants. Rerun, "
                    + "or pass --target-framework for the framework the tests load");
                Cache.Invalidate();
                return null;
            }
            var catalog = BuildTooling.LoadCatalog(catFile);
            Cache.Commit();
            if (TfMismatch(Tf, loaded) is { } other)
            {
                SetupLog.Line($"  ! the tests load {TargetFileName} built for {other}, not {Tf}: that build is what "
                    + "was instrumented and tested; pass a --target-framework the tests target, or a test project that targets "
                    + $"{Tf}, to change it");
            }
            UpToDate = Cache.CanReuse && File.GetLastWriteTimeUtc(catFile) == CatalogBefore;
            return catalog;
        }
    }

    /// <summary>The single-pass build's request: the run's targets as a list (ADR 0002), each from its own request, so
    /// every compile looks itself up by its output file name. A single target is a list of one.</summary>
    static InstrumentationRequest TargetList(IReadOnlyList<SinglePassTarget> targets) =>
        targets[0].Request with
        {
            CatalogPath = "",
            OnlyAssembly = "",
            OnlyTargetFramework = "",
            Targets = targets.Select(t => new InstrumentationTarget(t.Project, t.Request.OnlyAssembly,
                t.Request.OnlyTargetFramework, t.Request.CatalogPath)).ToList(),
        };

    /// <summary>The framework the tests loaded, when it isn't the <paramref name="tf"/> mutato resolved: a test
    /// project references its own best match among the target's TFMs, whatever --tf says. Null when they agree
    /// or either is unknown.</summary>
    internal static string? TfMismatch(string tf, string loaded)
    {
        if (loaded.Length == 0 || !tf.StartsWith("net", StringComparison.OrdinalIgnoreCase) || tf.Length < 4
            || !char.IsAsciiDigit(tf[3]) || tf.Contains("standard", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var version = tf[3..].Split('-')[0];
        // net8.0 is .NETCoreApp,Version=v8.0; net48 is .NETFramework,Version=v4.8.
        var expected = version.Contains('.')
            ? ".NETCoreApp,Version=v" + version
            : ".NETFramework,Version=v" + string.Join('.', version.ToCharArray());
        return string.Equals(loaded, expected, StringComparison.OrdinalIgnoreCase) ? null : loaded;
    }

    /// <summary>The catalog's framework and the loaded assembly's, when both are known and differ: the
    /// catalog then numbers another compile's mutants. Null when they agree or either is unknown.</summary>
    internal static (string Catalog, string Loaded)? CatalogFrameworkMismatch(string catalog, string loaded) =>
        catalog.Length > 0 && loaded.Length > 0 && !string.Equals(catalog, loaded, StringComparison.OrdinalIgnoreCase)
            ? (catalog, loaded)
            : null;

    /// <summary>Whether the build wrote <paramref name="catFile"/>, last written at <paramref name="before"/> when it
    /// started (default: absent).</summary>
    /// <summary><paramref name="objDll"/> when it was written at or after <paramref name="started"/>: the build compiled
    /// it. Only the framework the wrapper was asked to instrument: another framework's compile passes through plain on
    /// purpose. Null when it wasn't compiled.</summary>
    internal static string? CompiledSince(string objDll, DateTime started) =>
        File.Exists(objDll) && File.GetLastWriteTimeUtc(objDll) >= started ? objDll : null;

    /// <summary>Whether the wrapper instrumented the target in the build that started at <paramref name="started"/>,
    /// where no compile ledger says so (fsc-mutato keeps none): it rewrote the catalog, or wrote a recovery record. A
    /// bail deletes the catalog and leaves only the record, which must reach its reason, not read as a
    /// compile the wrapper passed through.</summary>
    internal static bool WrapperRanSince(string catFile, DateTime catalogBefore, DateTime started) =>
        RewrittenSince(catFile, catalogBefore)
        || File.Exists(InstrumentationRecovery.PathFor(catFile))
        && File.GetLastWriteTimeUtc(InstrumentationRecovery.PathFor(catFile)) >= started;

    static bool RewrittenSince(string catFile, DateTime before) =>
        File.Exists(catFile) && File.GetLastWriteTimeUtc(catFile) != before;

    static bool HasCatalog(string catFile) => File.Exists(catFile) && new FileInfo(catFile).Length > 0;

    /// <summary>
    /// Compile plain every project of the tests' graph that an earlier run instrumented as its target and this run
    /// doesn't. Nothing else would: MSBuild finds it up to date, the tests load its woven mutants, and their ids
    /// are the same small numbers as this run's. Found by the stamp that run left in its obj/mutato, so a project no run
    /// targeted costs a directory probe and nothing more; the stamp goes too, since it vouched for the woven build.
    /// </summary>
    static void ForgetFormerTargets(BuildTooling bt, string testsProject, IReadOnlyCollection<string> targets)
    {
        var keep = targets.Append(testsProject).Select(PathCanon.Full).ToHashSet(PathCanon.Comparer);
        foreach (var project in ProjectDiscovery.ReferenceClosure([testsProject], built: true).Select(PathCanon.Full))
        {
            var stamp = InstrumentCache.StampPath(
                Path.Combine(Path.GetDirectoryName(project)!, "obj", "mutato"), bt.Configuration);
            if (keep.Contains(project) || !File.Exists(stamp))
            {
                continue;
            }

            // Each framework's own output path, read rather than derived from one: a project can name its output per
            // framework, and the stamp goes below, so a woven file left in one of them would never be found again.
            // Each read sets its framework: the build that wove it may have had one set by a pin anywhere in the graph.
            // A former target is rare and is cleared once, so an evaluation per framework, all at once, is cheap.
            var tfms = bt.DetectTfms(project).DefaultIfEmpty("").ToList();
            bt.ReadPropsAhead(tfms.Select(tf => (project, (string?)tf, ObjDllProps)));
            foreach (var tf in tfms)
            {
                var props = bt.GetProps(project, tf, ObjDllProps);
                var objDll = props[0].Length == 0
                    ? null
                    : Path.Combine(props[2], props[1].Replace('\\', Path.DirectorySeparatorChar), props[0]);
                if (objDll is not null && File.Exists(objDll))
                {
                    File.Delete(objDll);
                }
            }
            try
            {
                File.Delete(stamp);
            }
            catch (IOException)
            {
                // The forced compile is what matters; a stamp left behind no longer matches its assembly.
            }
            SetupLog.Line(
                $"  {Path.GetFileName(project)}: an earlier run instrumented it as its target; compiling it plain");
        }
    }

    static readonly string[] ObjDllProps = ["TargetFileName", "IntermediateOutputPath", "MSBuildProjectDirectory"];

    /// <summary>Delete the target's obj assembly in every TFM, so the next build compiles it through the wrapper.
    /// The count deleted.</summary>
    static int ForceTargetCompile(string objDll, string tf, IEnumerable<string> tfms)
    {
        var forced = ObjAssembliesOfEveryTfm(objDll, tf, tfms).Where(File.Exists).ToList();
        foreach (var dll in forced)
        {
            File.Delete(dll);
        }
        return forced.Count;
    }

    /// <summary>The target's obj assembly at <paramref name="objDll"/> and at the same path for each of its other
    /// TFMs. The TFM names the assembly's own directory or its parent, alone (<c>Debug/net10.0</c>,
    /// <c>Debug/net10.0/linux-x64</c> under a RuntimeIdentifier) or as a <c>_</c>-separated part (<c>debug_net10.0</c>,
    /// <c>debug_net10.0_linux-x64</c>: artifacts output); what's below it stays as it is. No higher: a TFM-named
    /// directory above the output tree (<c>/repo/net8.0/obj/custom/</c>) belongs to something else. Only
    /// <paramref name="objDll"/> when neither names the TFM (a multi-targeted IntermediateOutputPath without one would
    /// have its TFMs overwrite each other anyway).</summary>
    internal static IEnumerable<string> ObjAssembliesOfEveryTfm(string objDll, string tf, IEnumerable<string> tfms)
    {
        yield return objDll;
        if (tf.Length == 0)
        {
            yield break;
        }
        var below = new List<string> { Path.GetFileName(objDll) };
        var dir = Path.GetDirectoryName(objDll);
        for (var level = 0; level < 2 && !string.IsNullOrEmpty(dir); level++, dir = Path.GetDirectoryName(dir))
        {
            var name = Path.GetFileName(dir);
            if (name.Length == 0)
            {
                yield break; // reached the root
            }
            if (TfmIn(name, tf) is { } at)
            {
                var parent = Path.GetDirectoryName(dir)!;
                foreach (var other in tfms.Where(t => !string.Equals(t, tf, StringComparison.OrdinalIgnoreCase)))
                {
                    yield return Path.Combine([parent, name[..at] + other + name[(at + tf.Length)..], .. below]);
                }
                yield break;
            }
            below.Insert(0, name);
        }
    }

    // Where tf sits in a directory name as a whole '_'-separated part: net10.0, debug_net10.0, debug_net10.0_linux-x64.
    static int? TfmIn(string name, string tf)
    {
        for (var at = name.IndexOf(tf, StringComparison.OrdinalIgnoreCase); at >= 0; at = name.IndexOf(
            tf,
            at + 1,
            StringComparison.OrdinalIgnoreCase))
        {
            var end = at + tf.Length;
            if ((at == 0 || name[at - 1] == '_') && (end == name.Length || name[end] == '_'))
            {
                return at;
            }
        }
        return null;
    }

    /// <summary>The "target obj assembly not found" warning, once the build is done: only when a skip was
    /// <paramref name="suspected"/> before it (<see cref="UpToDateSkipPlausible"/>) and the build then didn't compile
    /// the target. A build that compiled it instrumented it, so the warning would only be noise.</summary>
    internal static string? ObjMissingWarning(string objDll, bool suspected, bool compiled) =>
        suspected && !compiled
            ? $"  ! target obj assembly not found ({objDll}) — an up-to-date target may have skipped instrumentation"
            : null;

    // Whether MSBuild could plausibly skip the target's Csc as up to date even though the
    // obj assembly mutato derived is absent — the condition the "target obj assembly not
    // found" warning exists for. A compile can only be skipped when a previous build left
    // outputs of this configuration in this output tree: an existing configuration dir
    // (obj/mutato/<--configuration>/<tf>/ — or the real obj/<cfg> under --shared-output) means
    // some TFM of this target HAS built here, and the assembly being absent at the derived path
    // is exactly the derived-path-vs-built-path divergence to shout about. Nothing of this
    // configuration means the target has never built in this tree, the compile cannot be
    // skipped — and warning would make every first run open with a `!` about a state that is
    // simply normal.
    //
    // Artifacts output (UseArtifactsOutput) folds the configuration and TFM into ONE lower-case
    // pivot dir, obj/mutato/debug/ or obj/mutato/debug_<tf>/, so the dir above it is obj/mutato
    // itself, which mutato creates before the first build. There the configuration's outputs are
    // the sibling pivots: <cfg> and <cfg>_<any tfm>.
    internal static bool UpToDateSkipPlausible(string objDll, string tf)
    {
        var dir = Path.GetDirectoryName(objDll);
        var leaf = Path.GetFileName(dir);
        var parent = Path.GetDirectoryName(dir);
        if (string.IsNullOrEmpty(leaf) || string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            return false;
        }
        if (tf.Length > 0 && leaf.Equals(tf, StringComparison.OrdinalIgnoreCase))
        {
            return true; // obj/<cfg>/<tf>/: the configuration dir is the parent, and it exists
        }
        var cfg = tf.Length > 0 && leaf.EndsWith("_" + tf, StringComparison.OrdinalIgnoreCase)
            ? leaf[..^(tf.Length + 1)]
            : leaf;
        return Directory.EnumerateDirectories(parent).Select(Path.GetFileName).Any(n =>
            string.Equals(n, cfg, StringComparison.OrdinalIgnoreCase)
            || n!.StartsWith(cfg + "_", StringComparison.OrdinalIgnoreCase));
    }

    // The red-baseline causes that are not a broken test and that the failure list cannot
    // reveal on its own: a suite only green optimised (Debug extends local lifetimes and its async
    // state machines are classes), and, since the code under test is compiled optimized by
    // default, a test only green UNoptimized (a debugger-length lifetime, an exact stack depth or
    // trace). Offered only under the default configuration, since a user who already chose one
    // has already been down this road.
    internal static string? ConfigurationHint(string configuration, bool optimized) =>
        !string.Equals(configuration, BuildTooling.DefaultConfiguration, StringComparison.OrdinalIgnoreCase) ? null
            : optimized
                ? "built in Debug with the code under test optimized: if a test needs unoptimized code (an object kept alive to the end of its method, an exact stack depth or trace), try --no-optimize; if the suite's own CI tests Release, try --configuration Release."
                : "built in Debug: if the suite's own CI tests Release (allocation, GC-lifetime or timing assertions), try --configuration Release.";

    // Two-step: a prebuilt --tests dll — instrument the target on its own, then swap the
    // instrumented assembly into the test directory.
    private static BuildOutput? BuildTwoStep(RunPlan plan)
    {
        var bt = plan.Bt;
        var targetTfms = bt.DetectTfms(plan.Project);
        var tests = Path.GetFullPath(plan.Tests!);
        if (!File.Exists(tests))
        {
            SetupLog.Refuse($"tests not found: {tests}");
            return null;
        }
        var tf = TfmPolicy.Resolve(targetTfms, plan.Tf, tests, null);
        if (TfmPolicy.UnsupportedTarget(tf, Path.GetFileName(plan.Project)) is { } unsupported)
        {
            SetupLog.Refuse(unsupported);
            return null;
        }
        var targetFileName = bt.GetProp(plan.Project, tf, "TargetFileName");
        if (targetFileName.Length == 0)
        {
            SetupLog.Refuse($"could not resolve TargetFileName for {plan.Project} ({tf})");
            return null;
        }
        // Nothing above said what this run is about to mutate.
        SetupLog.Identity(plan.Identity(targetFileName, tf, Path.GetFileName(tests),
            RunHistory.TargetFrameworkOf(tests) is { Length: > 0 } loaded ? loaded : "prebuilt"));
        var target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(tests)!, targetFileName));
        if (!bt.IsInIsolatedOutput(target))
        {
            // Reachable only via an explicit --tests <dll>: the user pointed us
            // at build output we did not produce, so the instrumented swap lands there. Same
            // reasoning as the --shared-output warning — after the run nothing can tell.
            SetupLog.Urgent($"  ! instrumenting in place: {target} will hold a MUTATED assembly after this run "
                            + "(--test-assembly points outside mutato's private output tree). Rebuild or clean "
                            + "that directory before packaging.");
        }
        // No framework filter here: this build compiles the target alone, for tf, so there's no second compile to
        // keep out of the catalog. BuildTooling still guards against one.
        if (bt.InstrumentFromSource(plan.Project, tf, plan.Request(targetFileName), target) is not { } instrumented)
        {
            return null; // bailed to pass-through; BuildTooling already said why
        }
        return new BuildOutput(tests,
            [new BuiltPart(plan.Project, targetFileName, instrumented.Catalog, target, instrumented.Recovery,
                instrumented.Generated, instrumented.Declared)]);
    }
}
