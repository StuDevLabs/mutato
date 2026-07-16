using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Mutato;

namespace Mutato.Cli;

// The mutate pipeline. Resolve the target/test pair (flags, config, or discovery), build
// the target through csc-mutato (a type-aware Roslyn schemata rewrite emitting valid IL +
// a mutant catalog), then run its tests once per mutant in a pool of warm, coverage-
// filtered, in-process hosts — with a cold subprocess for static-ctor mutants and
// crash-respawn for hard failures — and report the score.
public static class Orchestrator
{
    // Experiment diagnostics (env-gated): MUTATO_VERDICT_LOG=<file> appends one line per
    // scored warm mutant — `id|status|kind|passed|failed|operator|location` — so offline
    // analysis (e.g. budget-policy replay) can join report streams to outcomes.
    private static readonly TextWriter? _verdictLog =
        Environment.GetEnvironmentVariable("MUTATO_VERDICT_LOG") is { Length: > 0 } p
            ? TextWriter.Synchronized(new StreamWriter(p, append: true) { AutoFlush = true })
            : null;

    private static void VerdictLog(Mutant m, string kind, string passed, string failed, int ceiling)
    {
        try { _verdictLog?.WriteLine($"{m.Id}|{m.Status}|{kind}|{passed}|{failed}|{m.Operator}|{m.Location}|{m.Symbol}|{ceiling}"); } catch { }
    }

    public static async Task<int> RunAsync(MutateOptions opts)
    {
        // Config: ./mutation-config.json (or --config <file>). CLI flags override it.
        var cwd = Directory.GetCurrentDirectory();
        var config = MutationConfig.Load(opts.Config, cwd, out var configPath);
        if (configPath is not null)
        {
            Console.WriteLine($"  config: {Path.GetRelativePath(cwd, configPath)}");
        }

        var project = opts.Project ?? config.Project;
        var tests = opts.Tests ?? config.Tests;
        var testsProject = opts.TestsProject ?? config.TestsProject;

        // Zero-config first run: nothing specified anywhere → discover a target/test pair.
        if (project is null && tests is null && testsProject is null)
        {
            if (ProjectDiscovery.Discover(cwd, Console.Error) is { } pair)
            {
                project = pair.Project;
                testsProject = pair.TestsProject;
                Console.WriteLine($"  discovered: {Path.GetRelativePath(cwd, project)}  " +
                                  $"(tests: {Path.GetRelativePath(cwd, testsProject)})");
            }
        }
        // --tests-project alone (e.g. the hooks package's /t:Mutate target): the target is
        // the test project's single non-test ProjectReference.
        else if (project is null && testsProject is not null
            && ProjectDiscovery.TargetForTests(Path.GetFullPath(testsProject)) is { } derived)
        {
            project = derived;
            Console.WriteLine($"  target: {Path.GetRelativePath(cwd, project)} (from {Path.GetFileName(testsProject)})");
        }

        if (project is null || (tests is null && testsProject is null))
        {
            Console.Error.WriteLine(
                "no project/tests resolved — pass --project with --tests/--tests-project, add a "
              + "mutation-config.json, or run `mutato init`. See `mutato --help`.");
            return 1;
        }

        // Canonical (symlink-resolved) paths only from here down — see CanonicalFullPath.
        project = BuildTooling.CanonicalFullPath(project);
        if (!File.Exists(project)) { Console.Error.WriteLine($"project not found: {project}"); return 1; }
        bool numericLiterals = opts.NumericLiterals || (config.NumericLiterals ?? false);
        bool dataDetail = opts.DataDetail || (config.DataDetail ?? false);
        bool includeGenerated = opts.IncludeGenerated || (config.IncludeGenerated ?? false);
        var bt = new BuildTooling(Path.GetDirectoryName(project)!, opts.Wrapper, numericLiterals, dataDetail, includeGenerated);
        var testClass = opts.TestClass ?? config.TestClass;
        var filter = opts.Filter ?? config.Filter;
        var files = opts.Files ?? config.Files;
        // "auto"/unset → let the worker auto-detect the host; an explicit value is passed through.
        var host = (opts.Host ?? config.Host) is { } hv && hv != "auto" ? hv : null;
        int workers = opts.Workers ?? config.Workers ?? Math.Max(1, Environment.ProcessorCount - 1);
        var self = Assembly.GetEntryAssembly()!.Location;
        void Say(string s) => Console.WriteLine(s);
        var sw = Stopwatch.StartNew();

        // 1. Build + instrument. Cooperative hooks are the TEST AUTHOR's opt-in: reference
        //    the optional Mutato.Testing library and flow MutationTesting.CancellationToken /
        //    call MutationTesting.DeclareOperationSize (or MutationTimeGuard.Wrap for
        //    TimeProviders) from your own test adapters — inert under a normal test run.
        //
        //    SINGLE PASS (--tests-project, no --target override): build the TEST project
        //    through csc-mutato. MSBuild flows CscToolPath down to project references, so the
        //    wrapper sees the whole graph; CSC_MUT_ONLY makes it mutate exactly the target's
        //    compilation and pass every other one through to the real csc verbatim. One
        //    build, the target compiles ONCE (instrumented), and MSBuild's own copy-local
        //    step lands it in the test dir — no second build, no dll swap. The target's
        //    compile is forced by deleting its obj-level assembly (everything else stays
        //    incremental; dependents skip when the deterministic ref assembly is unchanged).
        IReadOnlyList<Mutant> catalog;
        string tf, targetFileName;
        if (testsProject is not null && opts.Target is null)
        {
            testsProject = BuildTooling.CanonicalFullPath(testsProject);
            if (!File.Exists(testsProject))
            {
                Console.Error.WriteLine($"tests project not found: {testsProject}");
                return 1;
            }
            var testsTf = bt.PickTf(bt.DetectTfms(testsProject), null);
            tests = bt.GetProp(testsProject, testsTf, "TargetPath");   // resolvable pre-build
            tf = bt.ResolveTargetTf(bt.DetectTfms(project), opts.Tf ?? config.Tf, tests);
            var props = bt.GetProps(project, tf, "TargetFileName", "IntermediateOutputPath", "MSBuildProjectDirectory");
            targetFileName = props[0];
            if (targetFileName.Length == 0)
            {
                Console.Error.WriteLine($"could not resolve TargetFileName for {project} ({tf})");
                return 1;
            }
            // MSBuild path properties can mix separators (e.g. "obj\Debug/net10.0/") — normalize.
            var objDll = Path.Combine(props[2], props[1].Replace('\\', Path.DirectorySeparatorChar), targetFileName);
            if (File.Exists(objDll))
            {
                File.Delete(objDll);           // force the target's Csc this run
            }
            else
            {
                Say($"  ! target obj assembly not found ({objDll}) — an up-to-date target may skip instrumentation");
            }

            Say($"  single-pass: building {Path.GetFileName(testsProject)} ({testsTf}) + instrumented {targetFileName} ({tf}) via csc-mutato …");
            var tsw = Stopwatch.StartNew();
            var catFile = Path.GetTempFileName();
            var env = new Dictionary<string, string> { ["CSC_MUT_CATALOG"] = catFile, ["CSC_MUT_ONLY"] = targetFileName };
            if (filter is not null)
            {
                env["CSC_MUT_FILTER"] = filter;
            }

            if (files is not null)
            {
                env["CSC_MUT_FILES"] = files;
            }

            if (numericLiterals)
            {
                env["CSC_MUT_NUMERIC"] = "1";
            }

            if (dataDetail)
            {
                env["CSC_MUT_DATA_DETAIL"] = "1";
            }

            if (includeGenerated)
            {
                env["CSC_MUT_INCLUDE_GENERATED"] = "1";
            }

            bt.BuildViaWrapper(testsProject, testsTf, env, noIncremental: false);
            BuildTooling.ReportSkippedGenerated(catFile);
            if (new FileInfo(catFile).Length == 0)
            {
                Console.Error.WriteLine("single-pass build produced no mutant catalog — the target's compile was " +
                                        "skipped as up-to-date (obj assembly not deletable?); rerun or use --tests <dll>");
                return 1;
            }
            catalog = BuildTooling.LoadCatalog(catFile);
            Say($"  built + instrumented in {tsw.Elapsed.TotalSeconds:F1}s -> {Path.GetFileName(tests)}");
        }
        else
        {
            // Legacy two-step: a prebuilt --tests dll (or an explicit --target override) —
            // plain-build the tests if a project was given, instrument the target separately,
            // then swap the instrumented assembly into the test directory.
            if (testsProject is not null)
            {
                testsProject = BuildTooling.CanonicalFullPath(testsProject);
                if (!File.Exists(testsProject))
                {
                    Console.Error.WriteLine($"tests project not found: {testsProject}");
                    return 1;
                }
                var testsTf = bt.PickTf(bt.DetectTfms(testsProject), null);
                Say($"  tests: building {Path.GetFileName(testsProject)} ({testsTf}) …");
                var tsw = Stopwatch.StartNew();
                bt.Build(testsProject, testsTf);
                tests = bt.GetProp(testsProject, testsTf, "TargetPath");
                Say($"  tests built in {tsw.Elapsed.TotalSeconds:F1}s -> {Path.GetFileName(tests)}");
            }
            tests = Path.GetFullPath(tests!);
            if (!File.Exists(tests))
            {
                Console.Error.WriteLine($"tests not found: {tests}");
                return 1;
            }
            tf = bt.ResolveTargetTf(bt.DetectTfms(project), opts.Tf ?? config.Tf, tests);
            targetFileName = bt.GetProp(project, tf, "TargetFileName");
            if (targetFileName.Length == 0)
            {
                Console.Error.WriteLine($"could not resolve TargetFileName for {project} ({tf})");
                return 1;
            }
            var target = Path.GetFullPath(opts.Target ?? Path.Combine(Path.GetDirectoryName(tests)!, targetFileName));
            catalog = bt.InstrumentFromSource(project, tf, filter, files, target, targetFileName);
        }
        tests = Path.GetFullPath(tests!);
        if (!File.Exists(tests)) { Console.Error.WriteLine($"tests not found: {tests}"); return 1; }
        var testDir = Path.GetDirectoryName(tests)!;
        var tBuild = sw.Elapsed;

        // mutato drives a suite exactly three ways, in strict preference order (HostSelect.Auto):
        // xUnit v3's native console runner (marker: xunit.v3.core.dll), an in-process
        // Microsoft.Testing.Platform host (markers: xunit.v3.mtp-v*.dll / TUnit.Engine.dll —
        // the shims FrameworkShim can bind — or a bare Microsoft.Testing.Platform.dll), and —
        // LAST — the in-process VSTest adapter host (marker: *testadapter*.dll) for VSTest-only
        // suites (xUnit v2, NUnit, classic MSTest). A project deploying none of these has
        // nothing we can bind; fail fast with a comprehensible message instead of dying
        // mid-flight in a worker.
        {
            var hasXunitV3 = File.Exists(Path.Combine(testDir, "xunit.v3.core.dll"));
            var hasMtp = File.Exists(Path.Combine(testDir, "Microsoft.Testing.Platform.dll"));
            var hasVsTestAdapter = HostSelect.AdapterFiles(testDir).Length > 0;
            if (!hasXunitV3 && !hasMtp && !hasVsTestAdapter)
            {
                var (fw, fix) = DescribeRunnerless(testDir);
                Console.Error.WriteLine(
                    $"unsupported: {fw} deploys no test runner mutato can bind — mutato runs tests through "
                  + "Microsoft.Testing.Platform (MTP), xUnit v3's native runner, or a VSTest adapter, and this "
                  + "suite deploys none (no Microsoft.Testing.Platform.dll, no xunit.v3.core.dll, no "
                  + "*.TestAdapter.dll beside the tests).");
                Console.Error.WriteLine($"  Fix: {fix}");
                return 1;
            }
        }

        // Effective host: explicit --host wins, else the same auto-detection the worker
        // applies. Needed up front for the host-specific gates below and the cold-phase
        // recipe (the VSTest host can't cold-run via `dotnet exec tests.dll`).
        var effHost = host ?? HostSelect.Auto(testDir);
        if (effHost == "vstest")
        {
            var adapters = HostSelect.AdapterFiles(testDir);
            if (adapters.Length == 0)   // explicit --host vstest against a non-VSTest test dir
            {
                Console.Error.WriteLine("--host vstest: no VSTest adapter (*.TestAdapter.dll) found beside the tests");
                return 1;
            }
            Say($"  host: vstest — in-process VSTest adapter ({string.Join(", ", adapters.Select(Path.GetFileName))}), serial execution");
        }

        // The MTP-based warm hosts (mtp / tunit-direct→mtp fallback) run in-process and bind the
        // framework adapter (TUnit.Engine, xunit.v3.mtp-v*) against OUR Microsoft.Testing.Platform,
        // relying on forward roll (adapter built against MTP X binds our newer X+). That holds within
        // a major, but MTP 1.x→2.x was a breaking ABI change (e.g. IDataConsumer moved out of
        // Extensions.TestHost), so an adapter built against MTP 1.x throws TypeLoadException at
        // registration under our 2.x. Catch it here with a clear message instead of a mid-run crash.
        {
            var mtpDll = Path.Combine(testDir, "Microsoft.Testing.Platform.dll");
            if (effHost is "mtp" or "tunit-direct" && File.Exists(mtpDll))
            {
                Version? mtpVer = null;
                try { mtpVer = AssemblyName.GetAssemblyName(mtpDll).Version; } catch { }
                if (mtpVer is not null && mtpVer.Major < 2)
                {
                    Console.Error.WriteLine(
                        $"unsupported: the test suite is built against Microsoft.Testing.Platform {mtpVer} but mutato's "
                      + "warm host requires MTP 2.x — the 1.x→2.x major break relocated platform types (IDataConsumer), "
                      + "so the framework adapter throws TypeLoadException at registration under 2.x.");
                    Console.Error.WriteLine(
                        "  Fix: upgrade the test framework to a version built on MTP 2.x (e.g. a newer TUnit), or pin the "
                      + "adapter to MTP 2.x. (xUnit v3 suites use the separate --host xunit path and are unaffected.)");
                    return 1;
                }
            }
        }

        // No runtime to deploy, and no copy-count to police: the runtime (MutantContext) is
        // injected into the instrumented target, and every OTHER copy of it — the hooks'
        // Mutato.Runtime.dll beside the tests, the host's own — aliases the same corlib state
        // cells (see MutantContext's class doc). Nothing needs copying, patching, deleting, or
        // redirecting. The cold .cctor subprocess unifies through the same cells, seeded from
        // the MUTANT_ACTIVE_ID env var by whichever copy loads first.

        var cold = catalog.Where(m => m.MethodName == ".cctor").ToList();
        var warm = catalog.Where(m => m.MethodName != ".cctor").ToList();
        // Presentation boundary (E31): plain lines when piped/--plain, an inline live
        // dashboard on an interactive terminal. Build/instrument output above stayed
        // plain on purpose — it scrolls; the live region spans baseline → sweep.
        await using var ui = RunUi.Create(opts.Plain);
        var scopeLabel = (filter, files) switch
        {
            ({ } f, { } g) => $"{f} in {g}",
            ({ } f, null) => f,
            (null, { } g) => g,
            _ => "all types",
        };
        ui.CatalogReady(targetFileName, catalog.Count, catalog.Count(m => m.Source is not null),
            scopeLabel, warm.Count, cold.Count, workers);

        // Warm/coverage workers run out-of-process (`dotnet exec Mutato.Cli.dll --worker`);
        // WorkerPool owns the spawn recipe (incl. the synthesized shared-framework
        // runtimeconfig) and hands back a Worker to talk to each one over stdio.
        using var pool = new WorkerPool(tests, self, host, testClass);

        // 2. Coverage pass (one worker): baseline + which tests cover each mutant.
        ui.BaselineStarted();
        var covWorker = await pool.SpawnAsync();
        if (covWorker is null) { await ui.StopAsync(); Console.Error.WriteLine("worker failed to start"); return 1; }
        var covFile = Path.GetTempFileName();
        await covWorker.SendAsync($"COVER {covFile}");
        // The worker streams throttled "PRG <completed>" heartbeats while the suite runs —
        // surface them as baseline progress (this pass runs the WHOLE suite; on slow suites
        // it is minutes of otherwise-dead air).
        async Task<string?> ReadCovered()
        {
            while (true)
            {
                var l = await covWorker.ReadUntilAsync("", 300000);   // any line; silence for 5min = dead
                if (l is null)
                {
                    return null;
                }

                if (l.StartsWith("COVERED ", StringComparison.Ordinal))
                {
                    return l;
                }

                if (l.StartsWith("PRG ", StringComparison.Ordinal) && int.TryParse(l.AsSpan(4), out var n))
                {
                    ui.BaselineProgress(n, covWorker.TestCount);
                }
            }
        }
        var cov = (await ReadCovered())?.Split(' ');
        // tunit-direct discoverability (#51): a TUnit suite that auto-selected the MTP host may be
        // eligible for the fast direct host (5–15× per-mutant on fast suites) yet never learn it
        // exists. Probe eligibility on the still-warm coverage worker (no extra spawn) and, if
        // eligible, hint it at end of run. Gate == exactly the auto→mtp+TUnit case (host unset, a
        // TUnit engine present, no xUnit v3 native runner) so the probe only reaches a worker that
        // speaks it. Auto-host only — an explicit --host is an informed choice. Deliberately a HINT,
        // not auto-selection: the direct host can hang async-heavy suites (Dekaf), so surfacing-
        // not-switching keeps every run safe.
        bool directHostEligible = false;
        if (cov is not null && host is null
            && File.Exists(Path.Combine(testDir, "TUnit.Engine.dll"))
            && !File.Exists(Path.Combine(testDir, "xunit.v3.core.dll")))
        {
            try
            {
                await covWorker.SendAsync("PROBE-DIRECT");
                var probe = await covWorker.ReadUntilAsync("DIRECT-ELIGIBLE ", 120000);
                directHostEligible = probe is { } p && p.EndsWith(" 1", StringComparison.Ordinal);
            }
            catch { /* best-effort hint; never fail a run over it */ }
        }
        await covWorker.ByeAsync();
        if (cov is null)
        {
            await ui.StopAsync();
            Console.Error.WriteLine("coverage pass crashed — the warm host died running the suite. Worker stderr:");
            Console.Error.WriteLine(await covWorker.StderrTailAsync() ?? "  (no stderr captured)");
            return 1;
        }
        ui.BaselineResult(cov[3] == "0", cov[2], cov[3]);

        // A red baseline poisons every verdict downstream (a mutant "killed" by a test that
        // fails anyway proves nothing) — stop here instead of reporting unreliable numbers.
        if (cov[3] != "0" && !opts.BaselineOnly)
        {
            await ui.StopAsync();
            Console.Error.WriteLine($"baseline NOT green: {cov[2]} passed, {cov[3]} failed — aborting, mutation verdicts against a failing suite are meaningless.");
            if (File.Exists(covFile + ".fail"))
            {
                Console.Error.WriteLine("first failures:");
                foreach (var l in File.ReadLines(covFile + ".fail").Take(10))
                {
                    Console.Error.WriteLine("  " + l);
                }
            }
            Console.Error.WriteLine("fix or exclude the failing tests (e.g. --test-class <FQN>), then rerun; --baseline-only re-checks without mutating.");
            return 1;
        }

        if (opts.BaselineOnly)
        {
            await ui.StopAsync();
            if (File.Exists(covFile + ".fail"))
            {
                Say("  first baseline failures (instrumentation is not behaviour-preserving here):");
                foreach (var l in File.ReadLines(covFile + ".fail").Take(15))
                {
                    Say("    " + l);
                }
            }
            return cov[3] == "0" ? 0 : 2;
        }

        var covMap = new Dictionary<int, string[]>();
        foreach (var l in File.ReadLines(covFile))
        {
            var sp = l.Split('\t');
            covMap[int.Parse(sp[0])] = sp.Skip(1).Where(s => s.Length > 0).ToArray();
        }
        // Per-case baseline durations (ms) — for the adaptive timeout.
        var caseMs = new Dictionary<string, double>();
        if (File.Exists(covFile + ".time"))
        {
            foreach (var l in File.ReadLines(covFile + ".time"))
            {
                var sp = l.Split('\t');
                if (sp.Length == 2 && double.TryParse(sp[1], out var ms))
                {
                    caseMs[sp[0]] = ms;
                }
            }
        }
        // Per-test max magnitude reported through the cooperative budget guard — only present
        // when the tests route through an adapter (e.g. the auto-wrapped GuardedTimeProvider).
        // Turned into a per-mutant ceiling so a mutant that inflates an operation is killed at
        // the report site (no hang, no respawn) instead of at the outer timeout.
        var caseEnvelope = new Dictionary<string, double>();
        if (File.Exists(covFile + ".budget"))
        {
            foreach (var l in File.ReadLines(covFile + ".budget"))
            {
                var sp = l.Split('\t');
                if (sp.Length == 2 && double.TryParse(sp[1], out var v))
                {
                    caseEnvelope[sp[0]] = v;
                }
            }
        }

        if (caseEnvelope.Count > 0)
        {
            ui.Note($"  envelope guard armed: {caseEnvelope.Count} tests declared a baseline operation size (max {caseEnvelope.Values.Max():F0})"
                + (caseEnvelope.Count <= 3 ? $" [{string.Join(" | ", caseEnvelope.Keys.Select(k => k.Length > 60 ? k[..60] : k))}]" : ""));
        }

        var warmCovered = new List<Mutant>();
        foreach (var m in warm)
        {
            if (covMap.TryGetValue(m.Id, out var u) && u.Length > 0)
            {
                m.CoveringTests = u.Length;
                warmCovered.Add(m);
            }
            else
            {
                m.Status = MutantStatus.NoCoverage;
            }
        }

        var tCoverage = sw.Elapsed;

        // 3. Warm phase: coverage-filtered, sharded across N workers.
        // A mutant that hangs (Polly is a timeout/retry library — many mutants make a
        // delay/wait BLOCK, not spin, so the loop guard can't catch them) is a TIMEOUT
        // KILL. The budget is ADAPTIVE per mutant: k × the baseline runtime of its
        // covering tests, floored/ceilinged — so a mutant covered by fast tests is
        // killed in ~2s while a genuinely slow one gets headroom (no false timeouts).
        // The worker cancels cooperatively at that budget (no respawn where the test
        // honours cancellation); only truly-stuck native waits hit the orchestrator's
        // outer deadline and get hard-killed + respawned.
        // TIGHT by design: a mutant's covering tests take ~their baseline time unless the
        // mutant hangs, so budget = 4× that baseline (headroom for a legitimately-slower
        // mutated path) floored at 1.5s and ceilinged at --timeout (default 10s). Hangs
        // are then killed in ~1.5–10s instead of a flat 10s everywhere.
        int ceilingMs = (opts.Timeout ?? config.Timeout ?? 10) * 1000;
        int AdaptiveMs(Mutant m)
        {
            double sum = covMap[m.Id].Sum(u => caseMs.GetValueOrDefault(u));
            return (int)Math.Clamp(4.0 * sum, 1500, ceilingMs);
        }
        // Inactivity window for PRG-capable workers: a hang is SILENCE (no test completing),
        // so it only needs to cover the single slowest covering test's mutated runtime
        // (same 4× headroom) — independent of how many tests cover the mutant. This is what
        // lets a 200-covering-test mutant keep a 10s total budget while a hang inside it is
        // still killed in ~2s.
        int InactivityMs(Mutant m)
        {
            double max = covMap[m.Id].Select(u => caseMs.GetValueOrDefault(u)).DefaultIfEmpty(0).Max();
            return (int)Math.Clamp(4.0 * max + 500, 1500, ceilingMs);
        }
        // Per-mutant budget ceiling = k× the largest magnitude any covering test legitimately
        // reported (baseline). 0 when no covering test reported one (no adapter installed) — the
        // worker then leaves the budget guard off. Floored so small-magnitude tests still get
        // headroom; unbounded above (a legit large magnitude must not be false-killed).
        int EnvelopeCeiling(Mutant m)
        {
            double max = covMap[m.Id].Select(u => caseEnvelope.GetValueOrDefault(u)).DefaultIfEmpty(0).Max();
            return max <= 0 ? 0 : (int)Math.Max(50, 8.0 * max);
        }
        // LPT order: longest-budget (hang-prone, slow-suite) mutants first, so their waits
        // overlap the fast body across the pool instead of trailing into an idle drain.
        var queue = new ConcurrentQueue<Mutant>(warmCovered.OrderByDescending(AdaptiveMs));
        // Within each mutant, send covering tests fastest-first: bail ends the run at the
        // first failure, and a cheap test kills just as dead as an expensive one.
        foreach (var m in warmCovered)
        {
            covMap[m.Id] = covMap[m.Id].OrderBy(u => caseMs.GetValueOrDefault(u)).ToArray();
        }

        long warmMs = 0;
        int timeoutKilled = 0, crashKilled = 0, respawns = 0;
        // #110 / G-100 passed-count gate: reruns triggered by a would-be-survivor shortfall,
        // and the mutants whose covering tests never ran even after the rerun (scored Killed,
        // never a clean survivor).
        int requeued = 0, underRanKilled = 0;
        // A completed, zero-failure RUN is only trustworthy as a Survivor if it PROVES every
        // covering test ran: a host silently skips any covering uid it cannot match, so a
        // zero-/subset-match run (test-id drift between the coverage pass and this run) reports
        // no failures yet exercised the mutant with fewer tests than covered it — the exact
        // shape of a false Survived. `passed` is RES field f[2]; `covering` is m.CoveringTests.
        static bool UnderRan(string res, int covering)
        {
            var g = res.Split(' ');
            bool coop = g.Length > 4 && g[4] == "1";
            return !coop && g.Length > 3 && int.Parse(g[3]) == 0 && int.Parse(g[2]) < covering;
        }
        var hardKills = new ConcurrentBag<(Mutant m, int ceiling)>();
        var budgetOf = new ConcurrentDictionary<int, int>();   // mutant id -> adaptive budget used (ms)
        async Task Drive(int lane)
        {
            var worker = await pool.SpawnAsync();
            if (worker is null)
            {
                return;
            }

            while (queue.TryDequeue(out var m))
            {
                var tmo = AdaptiveMs(m);
                var inact = InactivityMs(m);
                budgetOf[m.Id] = tmo;
                ui.WarmStarted(lane, m);
                var t = Stopwatch.StartNew();
                // Each covering test travels with its OWN budget (4× its baseline + pipeline
                // headroom): the worker's watchdog kills the run as soon as the CURRENT test
                // overstays, so a hang inside a fast test dies in ~1s even when the mutant is
                // also covered by legitimately slow tests (which get their own big budgets).
                // U+001F separator: uids may contain spaces (TUnit tree-node ids), never \t/\x1f.
                var uidsWithBudget = covMap[m.Id].Select(u => $"{u}\u001f{(int)Math.Clamp(4.0 * caseMs.GetValueOrDefault(u) + 500, 1000, tmo)}").ToArray();
                async Task<string?> RunOnce()
                {
                    try
                    {
                        await worker.SendAsync($"RUN {m.Id} {tmo} {inact} {EnvelopeCeiling(m)}\t{string.Join("\t", uidsWithBudget)}");
                        return worker.Prg
                            ? await worker.ReadResRollingAsync($"RES {m.Id} ", tmo + 1500, inact + 1500)
                            : await worker.ReadUntilAsync($"RES {m.Id} ", tmo + 1500);   // outer = budget + grace
                    }
                    catch (Exception e) when (e is IOException or ObjectDisposedException)
                    {
                        // The worker died mid-flight (broken pipe on the RUN send, or its stdout closed) —
                        // a mutant that crashed the host, or a host killed out from under us. Treat exactly
                        // like a non-response: the null path below hard-kills + respawns instead of letting
                        // an unhandled broken-pipe abort the whole sweep.
                        return null;
                    }
                }
                var res = await RunOnce();
                // Passed-count gate (#110 / G-100): before trusting a would-be Survivor, the
                // covering tests must actually have run. A completed zero-failure run that
                // matched fewer tests than covered the mutant is re-run ONCE for a definitive
                // count — a transient drop then heals, while a persistent shortfall (real
                // test-id drift) is scored below, never a clean survivor.
                if (res is not null && UnderRan(res, m.CoveringTests))
                {
                    Interlocked.Increment(ref requeued);
                    res = await RunOnce();
                }
                t.Stop();
                m.TestMillis = t.ElapsedMilliseconds;
                if (res is null)
                {
                    // truly stuck past cancellation -> killed; hard-kill + respawn.
                    m.Status = MutantStatus.Killed;
                    Interlocked.Increment(ref crashKilled);
                    VerdictLog(m, "hard-kill", "0", "0", EnvelopeCeiling(m));
                    hardKills.Add((m, EnvelopeCeiling(m)));
                    ui.WarmFinished(lane, m, coopTimeout: false, hardKill: true);
                    ui.Respawn(lane);
                    worker.Kill();
                    worker = await pool.SpawnAsync();
                    if (worker is null)
                    {
                        return;
                    }

                    Interlocked.Increment(ref respawns);
                    continue;
                }
                Interlocked.Add(ref warmMs, t.ElapsedMilliseconds);
                var f = res.Split(' ');
                bool cancelled = f.Length > 4 && f[4] == "1";   // cooperative timeout (worker still alive)
                if (cancelled)
                {
                    Interlocked.Increment(ref timeoutKilled);
                }

                if (UnderRan(res, m.CoveringTests))
                {
                    // Still short after the definitive re-run: the covering tests never ran, so
                    // this is not a proven survivor. Score Killed — the conservative verdict this
                    // codebase gives every warm run it cannot trust (broken pipe, stuck host), and
                    // the same direction the cold path takes when a scoped run would exercise
                    // nothing ("run nothing -> exit 0 -> false Survived"). Never a clean survivor.
                    Interlocked.Increment(ref underRanKilled);
                    m.Status = MutantStatus.Killed;
                    VerdictLog(m, "under-ran", f[1], f[2], EnvelopeCeiling(m));
                }
                else
                {
                    m.Status = (int.Parse(f[3]) > 0 || cancelled) ? MutantStatus.Killed : MutantStatus.Survived;
                    VerdictLog(m, cancelled ? "coop-timeout" : "res", f[1], f[2], EnvelopeCeiling(m));
                }
                ui.WarmFinished(lane, m, cancelled, hardKill: false);
            }
            await worker.ByeAsync();
        }
        // 4. Cold phase: .cctor mutants each in a fresh test process — launched NOW so the
        // subprocesses (JIT + full-suite runs, seconds each) overlap the warm phase instead
        // of trailing it serially. They share nothing with the warm pool but CPU.
        // The class filter must match whatever runner `dotnet exec tests.dll` invokes — the
        // same spellings the warm shims use. Passing xUnit's native `-class` to an MTP
        // assembly (TUnit, or xUnit v3 built for MTP) makes it reject the option and exit
        // non-zero, scoring the mutant Killed spuriously; an unknown runner runs unfiltered.
        string[] ColdFilterArgs(string dir, string cls)
        {
            // xUnit v3 FIRST: even with an mtp-v2 adapter deployed, `dotnet exec tests.dll`
            // enters xunit's native in-proc console runner, which takes `-class` and REJECTS
            // `--filter-class` (exits non-zero -> every cold mutant scored Killed spuriously;
            // seen on the Brighter port). The mtp flavour only drives under an MTP host.
            if (File.Exists(Path.Combine(dir, "xunit.v3.core.dll")))
            {
                return ["-class", cls];   // xUnit v3 native console runner
            }

            if (File.Exists(Path.Combine(dir, "TUnit.Engine.dll")))
            {
                return ["--treenode-filter", $"/*/*/{cls.Split('.').Last()}/*"];
            }

            return [];   // unknown runner: don't risk an unrecognized option — run unfiltered
        }
        ui.SweepStarted(warmCovered.Count, warm.Count - warmCovered.Count, cold.Count);
        // Cold cooperative deadline: a one-shot subprocess has no host to call ArmDeadline,
        // so pass a budget via env and let MutantContext's cctor arm it (woven checkpoints +
        // MutationTesting.CancellationToken then work cold too). A cold run replays the FULL
        // unfiltered suite from a fresh JIT, so the budget is 4× the whole-suite baseline
        // plus fixed JIT slack — generous by construction (a false in-process timeout would
        // fail a legitimate test), floored, and kept under the 120s hard-kill backstop.
        int coldDeadlineMs = (int)Math.Clamp(4.0 * caseMs.Values.Sum() + 15000, 30000, 110000);
        var coldGate = new SemaphoreSlim(workers);
        var coldTask = Task.WhenAll(cold.Select(async m =>
        {
            await coldGate.WaitAsync();
            try
            {
                ui.ColdStarted(m);
                ProcessStartInfo psi;
                if (effHost == "vstest")
                {
                    // A VSTest test app's auto-generated Main is EMPTY — `dotnet exec tests.dll`
                    // would run nothing and exit 0, scoring every cold mutant Survived. Run the
                    // suite once through a fresh VSTest-host worker instead (--test-class rides
                    // along inside the recipe).
                    psi = pool.ColdRunPsi();
                }
                else
                {
                    psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                    psi.ArgumentList.Add("exec");
                    psi.ArgumentList.Add(tests);
                    if (testClass is not null)
                    {
                        foreach (var a in ColdFilterArgs(testDir, testClass))
                        {
                            psi.ArgumentList.Add(a);
                        }
                    }
                }

                psi.Environment["MUTANT_ACTIVE_ID"] = m.Id.ToString();
                psi.Environment["MUTANT_DEADLINE_MS"] = coldDeadlineMs.ToString();
                psi.Environment["DiffEngine_Disabled"] = "true";
                psi.Environment["Verify_DisableClipboard"] = "true";
                using var cp = Process.Start(psi)!;
                var so = cp.StandardOutput.ReadToEndAsync();
                var se = cp.StandardError.ReadToEndAsync();
                // Async wait — a blocking WaitForExit here would run INLINE on the spawning
                // thread (the async lambda has not yielded yet) and serialize the whole pool.
                using var killAt = new CancellationTokenSource(120000);
                try
                {
                    await cp.WaitForExitAsync(killAt.Token);
                    m.Status = cp.ExitCode != 0 ? MutantStatus.Killed : MutantStatus.Survived;
                }
                catch (OperationCanceledException) { m.Status = MutantStatus.Killed; }
                // The verdict is the exit code, already set. Kill the whole tree (best-effort) and
                // BOUND the stdout/stderr drain: a child that outlived the one-shot still holding the
                // pipe open — e.g. an ASP.NET in-memory host a mutant kept from disposing (alba) —
                // would otherwise hang `ReadToEnd` forever and stall the entire cold phase. Tree-kill
                // reaps a still-attached child; the bounded drain covers one already reparented past it.
                try { cp.Kill(entireProcessTree: true); } catch { }
                await Task.WhenAny(Task.WhenAll(so, se), Task.Delay(5000));
                ui.ColdFinished(m);
            }
            finally { coldGate.Release(); }
        }));

        await Task.WhenAll(Enumerable.Range(0, workers).Select(i => Drive(i + 1)));
        ui.WarmPhaseDone();
        var tWarm = sw.Elapsed;
        await coldTask;
        sw.Stop();
        await ui.SweepDone();

        // 5. Report. Data-table mutants (--data-detail) are RUN but scored as "data coverage",
        //    not adequacy — excluded from the score, the survivors list, and the exit gate.
        var scored = catalog.Where(m => !m.IsData).ToList();
        var dataMutants = catalog.Where(m => m.IsData).ToList();
        int killed = scored.Count(m => m.Status is MutantStatus.Killed);
        int survived = scored.Count(m => m.Status == MutantStatus.Survived);
        int nocov = scored.Count(m => m.Status == MutantStatus.NoCoverage);
        int denom = killed + survived;
        ui.Report("");
        ui.Report($"  mutants   : {scored.Count}   killed {killed} (timeout: {timeoutKilled} coop + {crashKilled} hard-kill)   survived {survived}   no-coverage {nocov}");
        if (requeued > 0)
        {
            // #110 / G-100: would-be survivors whose covering tests under-ran the coverage set
            // (test-id drift). Each was re-checked once; those still short were scored Killed,
            // not Survived. Surfaced so a systematic drift is visible, not a silent score shift.
            ui.Report($"  note      : {requeued} would-be survivor(s) re-checked (covering tests under-ran); {underRanKilled} still short → scored Killed, not Survived (possible test-id drift)");
        }
        double score = denom == 0 ? 0 : 100.0 * killed / denom;
        ui.Report($"  score     : {score:F1}% (covered)");
        if (dataMutants.Count > 0)
        {
            int dKilled = dataMutants.Count(m => m.Status is MutantStatus.Killed);
            int dDenom = dataMutants.Count(m => m.Status is MutantStatus.Killed or MutantStatus.Survived);
            double dCov = dDenom == 0 ? 0 : 100.0 * dKilled / dDenom;
            ui.Report($"  data cov  : {dCov:F1}% ({dKilled}/{dDenom} static-data-table entries pinned by tests, excluded from score)");
        }
        if (config.Thresholds is { } th)
        {
            // Report the standing vs configured thresholds. Turning this into a non-zero
            // exit-code gate (--threshold-break) is Milestone 2.
            var status = th.Break is { } b && score < b ? $"below break ({b}%)"
                : th.High is { } hi && score >= hi ? $"at/above high ({hi}%)"
                : "ok";
            ui.Report($"  threshold : {status}");
        }
        ui.Report($"  workers   : {workers} ({respawns} respawn),  warm {warmCovered.Count} covered @ ~{(warmCovered.Count > crashKilled ? warmMs / Math.Max(1, warmCovered.Count - crashKilled) : 0)} ms/mutant,  cold {cold.Count}");
        ui.Report($"  phases    : build {tBuild.TotalSeconds:F1}s · coverage {(tCoverage - tBuild).TotalSeconds:F1}s · warm {(tWarm - tCoverage).TotalSeconds:F1}s" +
            (cold.Count > 0 ? $" · cold +{(sw.Elapsed - tWarm).TotalSeconds:F1}s (overlapped)" : "") + $" · total {sw.Elapsed.TotalSeconds:F1}s");
        ui.Report($"  wall time : {sw.Elapsed.TotalSeconds:F1}s");
        if (!hardKills.IsEmpty)
        {
            ui.Report($"  hard-kill tail: {hardKills.Count(h => h.ceiling == 0)} unguarded (covering tests reported no budget baseline), " +
                $"{hardKills.Count(h => h.ceiling > 0)} guarded but under the ceiling");
            foreach (var (m, _) in hardKills.OrderBy(h => h.m.Id))
            {
                ui.Report($"    #{m.Id,-4} {m.Location,-44} {m.Operator,-12} budget {budgetOf.GetValueOrDefault(m.Id)}ms, {m.CoveringTests} covering  {m.Symbol}");
            }
        }
        // Per-mutant timing dump (warm phase) for tail/variance analysis.
        if (Environment.GetEnvironmentVariable("MUTATE_TIMING") is { Length: > 0 } timingFile)
        {
            var hardIds = hardKills.Select(h => h.m.Id).ToHashSet();
            File.WriteAllLines(timingFile, warmCovered
                .OrderByDescending(m => m.TestMillis)
                .Select(m => $"{m.Id}\t{m.Location}\t{m.Operator}\t{m.CoveringTests}\t{budgetOf.GetValueOrDefault(m.Id)}\t{m.TestMillis}\t{m.Status}\t{(hardIds.Contains(m.Id) ? "HARD" : "")}")
                .Prepend("id\tlocation\toperator\tcovering\tbudgetMs\telapsedMs\tstatus\thardKill"));
            ui.Report($"  timing TSV: {timingFile}");
        }

        var survivors = scored.Where(m => m.Status == MutantStatus.Survived).ToList();
        if (survivors.Count > 0)
        {
            ui.Report($"\n  {survivors.Count} surviving mutants (test gaps):");
            ui.Report(MutantPresenter.RenderReport(survivors));
        }
        static void WriteReport(string path, string content)
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            File.WriteAllText(path, content);
        }
        if (directHostEligible)
        {
            ui.Report("");
            ui.Report("  tip: this TUnit suite is eligible for the fast direct host — rerun with " +
                "--host tunit-direct for a warmer, faster sweep (it feature-detects per run and falls back to MTP if needed).");
        }
        if ((opts.Json ?? config.Json) is { } jf) { WriteReport(jf, ReportSchema.BuildReport(catalog, coveredBy: covMap)); ui.Report($"  Stryker JSON: {jf}"); }
        if ((opts.Html ?? config.Html) is { } hf) { WriteReport(hf, MutantPresenter.RenderHtml(catalog, targetFileName)); ui.Report($"  HTML report: {hf}"); }
        return denom > 0 && survived == 0 ? 0 : (survived > 0 ? 2 : 0);
    }

    /// <summary>Name the runnerless framework deployed beside the tests and the concrete step
    /// to get a bindable runner in place, so the fail-fast is actionable rather than a bare
    /// "unsupported". Detection is by the framework's own assembly beside the tests (xUnit v2
    /// ships xunit.core.dll / xunit.execution.*.dll — note v3 is xunit.v3.*; NUnit ships
    /// nunit.framework.dll; MSTest ships Microsoft.VisualStudio.TestPlatform.TestFramework.dll).
    /// Since the VSTest host shipped this only fires for projects with no adapter package at
    /// all (framework referenced, runner never installed).</summary>
    private static (string Framework, string Fix) DescribeRunnerless(string testDir)
    {
        bool Has(string dll) => File.Exists(Path.Combine(testDir, dll));

        if (Has("nunit.framework.dll"))
        {
            return ("NUnit",
                "add the NUnit3TestAdapter package (mutato binds its VSTest adapter in-process), "
              + "or enable the MTP runner — NUnit3TestAdapter 6.x plus <EnableNUnitRunner>true</EnableNUnitRunner>.");
        }

        if (Has("xunit.core.dll") || Has("xunit.execution.dotnet.dll"))
        {
            return ("xUnit v2",
                "add the xunit.runner.visualstudio package (mutato binds its VSTest adapter in-process), "
              + "or migrate the tests to xUnit v3 (mutato runs it natively via --host xunit).");
        }

        if (Has("Microsoft.VisualStudio.TestPlatform.TestFramework.dll"))
        {
            return ("MSTest",
                "add the MSTest.TestAdapter package (mutato binds its VSTest adapter in-process), "
              + "or enable the MTP runner — MSTest 3.2+ plus <EnableMSTestRunner>true</EnableMSTestRunner>.");
        }

        return ("this test suite",
            "run the suite on Microsoft.Testing.Platform (MTP) — e.g. TUnit, xUnit v3 with "
          + "xunit.v3.core.mtp-v2, MSTest 3.2+ with EnableMSTestRunner, or NUnit with EnableNUnitRunner "
          + "— use xUnit v3's native runner, or deploy a VSTest adapter (*.TestAdapter.dll) beside the tests.");
    }
}
