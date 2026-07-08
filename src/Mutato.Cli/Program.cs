using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mutato;
using Mutato.Cli;

// ============================================================================
// mutato — a source-rewrite mutation tester (warm in-process runners).
//   Build the target project through the bundled csc-mutato compiler wrapper — a
//   type-aware Roslyn schemata rewrite, so the real compiler emits the mutants
//   and the IL is valid by construction — then run its tests once per mutant in
//   a pool of warm, coverage-filtered, in-process hosts, with a cold subprocess
//   for static-ctor mutants and crash-respawn for hard failures.
// ============================================================================

string? Arg(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
bool Flag(string name) => args.Contains(name);
// A CLI flag always overrides the config-file value (which may be null = unset).
string? OptS(string name, string? cfg) => Arg(name) ?? cfg;

// ---- WORKER MODE (spawned internally) --------------------------------------
if (Flag("--worker"))
{
    var wTests = Path.GetFullPath(Arg("--tests")!);
    var wDir = Path.GetDirectoryName(wTests)!;
    // The runtime the mutated code calls into is INJECTED into the target assembly — a
    // separate COPY of MutantContext from the host's own. That's fine: all copies alias
    // the same corlib state cells (see MutantContext's class doc), so the host mutates
    // state through its own typed copy and the target (and any opt-in test hooks) see it.
    // No redirects, no reflection bridge — the worker just uses MutantContext directly.
    // Resolver must be installed before the worker types JIT (they reference the
    // framework/platform assemblies that live beside the test assembly).
    AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
    {
        var name = new AssemblyName(e.Name).Name!;
        var p = Path.Combine(wDir, name + ".dll");
        return File.Exists(p) ? Assembly.LoadFrom(p) : null;
    };
    // Host selection: explicit --host wins; otherwise auto — xUnit v3 targets use the
    // battle-tested in-process host (it also cancels cooperatively, which MTP can't),
    // anything else goes through the framework-agnostic MTP host (TUnit, ...). The direct
    // TUnit host (tunit-direct) is opt-in only: it's the fastest per-RUN but falls back to
    // MTP for anything it can't host faithfully (data sources, hooks, injection).
    var hostKind = Arg("--host") ?? (File.Exists(Path.Combine(wDir, "xunit.v3.core.dll")) ? "xunit" : "mtp");
    if (hostKind == "tunit-direct")
    {
        await TUnitDirectWorker.Run(wTests, Arg("--test-class"));
    }
    else if (hostKind == "mtp")
    {
        await MtpWorker.Run(wTests, Arg("--test-class"));
    }
    else
    {
        await XunitV3Worker.Run(wTests, Arg("--test-class"));
    }

    return 0;
}

// ---- INIT VERB --------------------------------------------------------------
// `mutato init` — one-command repo setup: hooks package + config + CI tool hint.
if (args.Length > 0 && args[0] == "init")
{
    return InitCommand.Run(args, Directory.GetCurrentDirectory());
}

// ---- ORCHESTRATOR ----------------------------------------------------------
// Config: ./mutation-config.json (or --config <file>). CLI flags override it.
var cwd = Directory.GetCurrentDirectory();
var config = MutationConfig.Load(Arg("--config"), cwd, out var configPath);
if (configPath is not null)
{
    Console.WriteLine($"  config: {Path.GetRelativePath(cwd, configPath)}");
}

var project = OptS("--project", config.Project) ?? Arg("--source-project");
var tests = OptS("--tests", config.Tests);
var testsProject = OptS("--tests-project", config.TestsProject);

// Zero-config first run: nothing specified anywhere → discover a target/test pair.
if (!Flag("--help") && project is null && tests is null && testsProject is null)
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
else if (!Flag("--help") && project is null && testsProject is not null
    && ProjectDiscovery.TargetForTests(Path.GetFullPath(testsProject)) is { } derived)
{
    project = derived;
    Console.WriteLine($"  target: {Path.GetRelativePath(cwd, project)} (from {Path.GetFileName(testsProject)})");
}

if (Flag("--help") || project is null || (tests is null && testsProject is null))
{
    Console.WriteLine("""
        mutato — mutation testing via type-aware source rewrite (csc-mutato)

        First time in a repo?  `mutato init` adds the Mutato.Testing hooks
        package to the test project and writes a starter mutation-config.json
        (`mutato init --help` for its options).

        With no --project/--tests, reads ./mutation-config.json if present, else
        auto-discovers a target/test project pair under the current directory
        (preferring test projects that reference Mutato.Testing).

          --config <file>           config file (default: ./mutation-config.json);
                                    CLI flags below override its values
          --project <csproj>        project to mutate (config/auto-discovered if omitted)
          --tests <tests.dll>       test assembly that exercises it
          --tests-project <csproj>  OR single-pass build: the test project is built
                                    through csc-mutato (target instrumented, everything
                                    else passthrough+incremental) and the test assembly
                                    located from it — no separate instrument build

        Cooperative hooks (optional): reference the Mutato.Testing library from the
        test project and wire its hooks where YOUR tests control time/waiting —
        MutationTesting.Report/Checkpoint, or MutationTimeGuard.Wrap(timeProvider).
        Slow/deadlocking mutants then die in-process at the request site instead of
        hanging to the timeout. Inert under a normal test run.
          --tf <tfm>                target framework to build (default: auto-detect,
                                    matched to the test assembly's runtime)
          --target <dll>            the test-dir copy of the target to overwrite
                                    (default: derived from the project)
          --filter <Ns.Or.Type>     restrict mutation to this type / namespace prefix
          --test-class <FQN>        restrict the tests run to this class (default: all)
          --host <xunit|mtp|tunit-direct>
                                    warm-host flavour (default: auto-detect) —
                                    xunit = in-process xUnit v3 host, mtp = framework-
                                    agnostic Microsoft.Testing.Platform host (xUnit v3,
                                    TUnit, ...). Auto picks xunit for xUnit v3 targets,
                                    mtp for everything else. tunit-direct = opt-in fast
                                    TUnit host (no per-RUN MTP pipeline; falls back to mtp
                                    for suites using data sources/hooks/injection)
          --workers <N>             parallel warm workers (default: CPUs-1)
          --timeout <s>             per-mutant budget ceiling (default 10)
          --numeric-literals        also mutate numeric literals (noisy; off by default)
          --data-detail             mutate every entry of large static data tables as a
                                    separate 'data coverage' bucket (excluded from the
                                    score). Default: each table is one collapsed mutant.
          --plain                   line-oriented output (no live dashboard); automatic
                                    when output is redirected or NO_COLOR is set
          --baseline-only           instrument + baseline, then stop
          --json <file>             write a Stryker-schema mutation report
          --html <file>             write a self-contained HTML report
          --wrapper <path>          csc-mutato override (default: bundled beside mutato)

        e.g.  mutato --project src/Polly.Core/Polly.Core.csproj \
                     --tests-project test/Polly.Core.Tests/Polly.Core.Tests.csproj \
                     --filter Polly.Retry.RetryHelper -w 4
        """);
    return project is null || (tests is null && testsProject is null) ? 1 : 0;
}

project = Path.GetFullPath(project);
if (!File.Exists(project)) { Console.Error.WriteLine($"project not found: {project}"); return 1; }
var (dotnet, cscDll) = FindCsc();
var wrapperExe = ResolveWrapper(Arg("--wrapper"));
var testClass = OptS("--test-class", config.TestClass);
var filter = OptS("--filter", config.Filter);
// "auto"/unset → let the worker auto-detect the host; an explicit value is passed through.
var host = OptS("--host", config.Host) is { } hv && hv != "auto" ? hv : null;
bool numericLiterals = Flag("--numeric-literals") || (config.NumericLiterals ?? false);
bool dataDetail = Flag("--data-detail") || (config.DataDetail ?? false);
int workers = int.TryParse(Arg("--workers") ?? Arg("-w"), out var wn) ? wn : (config.Workers ?? Math.Max(1, Environment.ProcessorCount - 1));
var self = Assembly.GetEntryAssembly()!.Location;
void Say(string s) => Console.WriteLine(s);
var sw = Stopwatch.StartNew();

// 1. Build + instrument. Cooperative hooks are the TEST AUTHOR's opt-in: reference
//    the optional Mutato.Testing library and call MutationTesting.Report/Checkpoint
//    (or MutationTimeGuard.Wrap for TimeProviders) from your own test adapters — the
//    library is inert under a normal test run.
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
if (testsProject is not null && Arg("--target") is null)
{
    testsProject = Path.GetFullPath(testsProject);
    if (!File.Exists(testsProject))
    {
        Console.Error.WriteLine($"tests project not found: {testsProject}");
        return 1;
    }
    var testsTf = PickTf(DetectTfms(testsProject), null);
    tests = GetProp(testsProject, testsTf, "TargetPath");   // resolvable pre-build
    tf = OptS("--tf", config.Tf) ?? PickTf(DetectTfms(project), tests);
    var props = GetProps(project, tf, "TargetFileName", "IntermediateOutputPath", "MSBuildProjectDirectory");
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

    if (numericLiterals)
    {
        env["CSC_MUT_NUMERIC"] = "1";
    }

    if (dataDetail)
    {
        env["CSC_MUT_DATA_DETAIL"] = "1";
    }

    BuildViaWrapper(testsProject, testsTf, env, noIncremental: false);
    if (new FileInfo(catFile).Length == 0)
    {
        Console.Error.WriteLine("single-pass build produced no mutant catalog — the target's compile was " +
                                "skipped as up-to-date (obj assembly not deletable?); rerun or use --tests <dll>");
        return 1;
    }
    catalog = LoadCatalog(catFile);
    Say($"  built + instrumented in {tsw.Elapsed.TotalSeconds:F1}s -> {Path.GetFileName(tests)}");
}
else
{
    // Legacy two-step: a prebuilt --tests dll (or an explicit --target override) —
    // plain-build the tests if a project was given, instrument the target separately,
    // then swap the instrumented assembly into the test directory.
    if (testsProject is not null)
    {
        testsProject = Path.GetFullPath(testsProject);
        if (!File.Exists(testsProject))
        {
            Console.Error.WriteLine($"tests project not found: {testsProject}");
            return 1;
        }
        var testsTf = PickTf(DetectTfms(testsProject), null);
        Say($"  tests: building {Path.GetFileName(testsProject)} ({testsTf}) …");
        var tsw = Stopwatch.StartNew();
        Build(testsProject, testsTf);
        tests = GetProp(testsProject, testsTf, "TargetPath");
        Say($"  tests built in {tsw.Elapsed.TotalSeconds:F1}s -> {Path.GetFileName(tests)}");
    }
    tests = Path.GetFullPath(tests!);
    if (!File.Exists(tests))
    {
        Console.Error.WriteLine($"tests not found: {tests}");
        return 1;
    }
    tf = OptS("--tf", config.Tf) ?? PickTf(DetectTfms(project), tests);
    targetFileName = GetProp(project, tf, "TargetFileName");
    if (targetFileName.Length == 0)
    {
        Console.Error.WriteLine($"could not resolve TargetFileName for {project} ({tf})");
        return 1;
    }
    var target = Path.GetFullPath(Arg("--target") ?? Path.Combine(Path.GetDirectoryName(tests)!, targetFileName));
    catalog = InstrumentFromSource(project, tf, filter, target, targetFileName);
}
tests = Path.GetFullPath(tests!);
if (!File.Exists(tests)) { Console.Error.WriteLine($"tests not found: {tests}"); return 1; }
var testDir = Path.GetDirectoryName(tests)!;
var tBuild = sw.Elapsed;

// The MTP-based warm hosts (mtp / tunit-direct→mtp fallback) run in-process and bind the
// framework adapter (TUnit.Engine, xunit.v3.mtp-v*) against OUR Microsoft.Testing.Platform,
// relying on forward roll (adapter built against MTP X binds our newer X+). That holds within
// a major, but MTP 1.x→2.x was a breaking ABI change (e.g. IDataConsumer moved out of
// Extensions.TestHost), so an adapter built against MTP 1.x throws TypeLoadException at
// registration under our 2.x. Catch it here with a clear message instead of a mid-run crash.
{
    var effHost = host ?? (File.Exists(Path.Combine(testDir, "xunit.v3.core.dll")) ? "xunit" : "mtp");
    var mtpDll = Path.Combine(testDir, "Microsoft.Testing.Platform.dll");
    if (effHost is "mtp" or "tunit-direct" && File.Exists(mtpDll))
    {
        Version? mtpVer = null;
        try { mtpVer = System.Reflection.AssemblyName.GetAssemblyName(mtpDll).Version; } catch { }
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
await using var ui = RunUi.Create(Flag("--plain"));
ui.CatalogReady(targetFileName, catalog.Count, catalog.Count(m => m.Source is not null),
    filter ?? "all types", warm.Count, cold.Count, workers);

// --- worker plumbing --------------------------------------------------------
// The warm worker is `dotnet exec Mutato.Cli.dll`, so it runs under mutato's OWN
// runtimeconfig — which references only Microsoft.NETCore.App. Test projects that
// pull in a shared framework (e.g. <FrameworkReference Include="Microsoft.AspNetCore.App"/>)
// depend on assemblies (DI.Abstractions, ...) that live in that framework and are NOT
// copied to the test output dir — so the worker can't resolve them and fails to start.
// Fix: synthesize a worker runtimeconfig that KEEPS mutato's net10 Microsoft.NETCore.App
// but ADDS every extra shared framework the test references (pinned to the worker's own
// runtime version, so roll-forward hosts net8 tests too). Written once, reused per Spawn.
var workerRuntimeConfig = BuildWorkerRuntimeConfig();
string? BuildWorkerRuntimeConfig()
{
    try
    {
        var testRc = Path.ChangeExtension(tests, ".runtimeconfig.json");
        var selfRc = Path.ChangeExtension(self, ".runtimeconfig.json");
        if (!File.Exists(testRc) || !File.Exists(selfRc)) { return null; }
        var testFx = JsonNode.Parse(File.ReadAllText(testRc))?["runtimeOptions"]?["frameworks"]?.AsArray();
        var extra = testFx?.Where(f => (string?)f?["name"] is { } n && !n.Equals("Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase)).ToList();
        if (extra is null || extra.Count == 0) { return null; } // nothing beyond the base framework — mutato's own config is fine
        var selfNode = JsonNode.Parse(File.ReadAllText(selfRc))!;
        var ro = selfNode["runtimeOptions"]!.AsObject();
        var baseVersion = (string?)ro["framework"]?["version"] ?? "10.0.0";
        var arr = new JsonArray { new JsonObject { ["name"] = "Microsoft.NETCore.App", ["version"] = baseVersion } };
        foreach (var name in extra.Select(f => (string?)f!["name"]).Where(n => n is not null).Distinct())
        {
            arr.Add(new JsonObject { ["name"] = name, ["version"] = baseVersion });
        }
        ro.Remove("framework");
        ro["frameworks"] = arr;
        var outPath = Path.Combine(Path.GetTempPath(), "mutato-worker-" + Guid.NewGuid().ToString("N") + ".runtimeconfig.json");
        File.WriteAllText(outPath, selfNode.ToJsonString());
        return outPath;
    }
    catch { return null; }
}
ProcessStartInfo WorkerPsi()
{
    var psi = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    psi.ArgumentList.Add("exec");
    if (workerRuntimeConfig is not null)
    {
        psi.ArgumentList.Add("--runtimeconfig");
        psi.ArgumentList.Add(workerRuntimeConfig);
    }
    psi.ArgumentList.Add(self);
    psi.ArgumentList.Add("--worker");
    psi.ArgumentList.Add("--tests");
    psi.ArgumentList.Add(tests);
    if (host is not null)
    {
        psi.ArgumentList.Add("--host");
        psi.ArgumentList.Add(host);
    }
    if (testClass is not null)
    {
        psi.ArgumentList.Add("--test-class");
        psi.ArgumentList.Add(testClass);
    }
    psi.Environment["TESTINGPLATFORM_TELEMETRY_OPTOUT"] = "1";
    // Mutation testing fails tests by design; for Verify-based snapshot tests that would pop a
    // diff tool and write the clipboard on every failure. Suppress both in the test runtime.
    psi.Environment["DiffEngine_Disabled"] = "true";
    psi.Environment["Verify_DisableClipboard"] = "true";
    return psi;
}
async Task<string?> ReadUntil(Process p, string prefix, int timeoutMs)
{
    while (true)
    {
        var read = p.StandardOutput.ReadLineAsync();
        if (await Task.WhenAny(read, Task.Delay(timeoutMs)) != read)
        {
            return null;
        }

        var l = await read;
        if (l is null)
        {
            return null;
        }

        if (l.StartsWith(prefix))
        {
            return l;
        }
    }
}
// Each worker's drained stderr, kept so a crash AFTER a successful READY (e.g. the host
// blows up running the suite in the coverage/RUN pass) can still surface the real exception
// instead of an opaque "coverage pass crashed" / silent respawn. Keyed by the worker process.
var stderrOf = new ConcurrentDictionary<Process, Task<string>>();
async Task<(Process wp, bool prg, int testCount)?> Spawn()
{
    var wp = Process.Start(WorkerPsi())!;
    var errTask = Task.Run(() => wp.StandardError.ReadToEnd());
    stderrOf[wp] = errTask;
    var ready = await ReadUntil(wp, "READY", 120000);
    if (ready is null)
    {
        // The worker died before signalling READY — surface its stderr (swallowed
        // otherwise) so startup failures aren't just an opaque "worker failed to start".
        try { wp.Kill(entireProcessTree: true); } catch { }
        var err = await errTask;
        if (!string.IsNullOrWhiteSpace(err))
        {
            Console.Error.WriteLine(err.Length > 4000 ? err[^4000..] : err);
        }
        return null;
    }
    // "READY <cases> PRG" — cases is 0 when the host can't count up front (MTP).
    var parts = ready.Split(' ');
    return (wp, ready.Contains(" PRG"), parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : 0);
}
// Best-effort tail of a (now-dead) worker's stderr, for crash diagnostics.
async Task<string?> WorkerStderr(Process wp)
{
    if (!stderrOf.TryGetValue(wp, out var t))
    {
        return null;
    }
    if (await Task.WhenAny(t, Task.Delay(2000)) != t)
    {
        return null;
    }
    var err = await t;
    return string.IsNullOrWhiteSpace(err) ? null : (err.Length > 4000 ? err[^4000..] : err);
}
// Like ReadUntil, but with a rolling deadline: the worker streams throttled "PRG" heartbeats
// on test completion, so a HANG is silence — hard-kill after inactivityMs without a line
// instead of waiting out the (suite-size-scaled) total budget. totalMs stays the ceiling.
async Task<string?> ReadResRolling(Process p, string prefix, int totalMs, int inactivityMs)
{
    long start = Environment.TickCount64, last = start;
    while (true)
    {
        var now = Environment.TickCount64;
        var wait = (int)(Math.Min(start + totalMs, last + inactivityMs) - now);
        if (wait <= 0)
        {
            return null;
        }

        var read = p.StandardOutput.ReadLineAsync();
        if (await Task.WhenAny(read, Task.Delay(wait)) != read)
        {
            return null;
        }

        var l = await read;
        if (l is null)
        {
            return null;
        }

        if (l.StartsWith(prefix))
        {
            return l;
        }

        if (l.StartsWith("PRG "))
        {
            last = Environment.TickCount64;
        }
    }
}

// 2. Coverage pass (one worker): baseline + which tests cover each mutant.
ui.BaselineStarted();
var covSpawned = await Spawn();
if (covSpawned is null) { await ui.StopAsync(); Console.Error.WriteLine("worker failed to start"); return 1; }
var (covProc, _, covTestCount) = covSpawned.Value;
var covFile = Path.GetTempFileName();
await covProc.StandardInput.WriteLineAsync($"COVER {covFile}");
await covProc.StandardInput.FlushAsync();
// The worker streams throttled "PRG <completed>" heartbeats while the suite runs —
// surface them as baseline progress (this pass runs the WHOLE suite; on slow suites
// it is minutes of otherwise-dead air).
async Task<string?> ReadCovered()
{
    while (true)
    {
        var l = await ReadUntil(covProc, "", 300000);   // any line; silence for 5min = dead
        if (l is null)
        {
            return null;
        }

        if (l.StartsWith("COVERED "))
        {
            return l;
        }

        if (l.StartsWith("PRG ") && int.TryParse(l.AsSpan(4), out var n))
        {
            ui.BaselineProgress(n, covTestCount);
        }
    }
}
var cov = (await ReadCovered())?.Split(' ');
try { await covProc.StandardInput.WriteLineAsync("BYE"); covProc.WaitForExit(2000); } catch { }
if (cov is null)
{
    await ui.StopAsync();
    Console.Error.WriteLine("coverage pass crashed — the warm host died running the suite. Worker stderr:");
    Console.Error.WriteLine(await WorkerStderr(covProc) ?? "  (no stderr captured)");
    return 1;
}
ui.BaselineResult(cov[3] == "0", cov[2], cov[3]);

// A red baseline poisons every verdict downstream (a mutant "killed" by a test that
// fails anyway proves nothing) — stop here instead of reporting unreliable numbers.
if (cov[3] != "0" && !Flag("--baseline-only"))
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

if (Flag("--baseline-only"))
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
var caseBudget = new Dictionary<string, double>();
if (File.Exists(covFile + ".budget"))
{
    foreach (var l in File.ReadLines(covFile + ".budget"))
    {
        var sp = l.Split('\t');
        if (sp.Length == 2 && double.TryParse(sp[1], out var v))
        {
            caseBudget[sp[0]] = v;
        }
    }
}

if (caseBudget.Count > 0)
{
    ui.Note($"  budget guard armed: {caseBudget.Count} tests reported a baseline magnitude (max {caseBudget.Values.Max():F0})"
        + (caseBudget.Count <= 3 ? $" [{string.Join(" | ", caseBudget.Keys.Select(k => k.Length > 60 ? k[..60] : k))}]" : ""));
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
int ceilingMs = (int.TryParse(Arg("--timeout"), out var ts) ? ts : (config.Timeout ?? 10)) * 1000;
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
int BudgetCeiling(Mutant m)
{
    double max = covMap[m.Id].Select(u => caseBudget.GetValueOrDefault(u)).DefaultIfEmpty(0).Max();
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
var hardKills = new ConcurrentBag<(Mutant m, int ceiling)>();
var budgetOf = new ConcurrentDictionary<int, int>();   // mutant id -> adaptive budget used (ms)
async Task Drive(int lane)
{
    var spawned = await Spawn();
    if (spawned is null)
    {
        return;
    }

    var (wp, prg, _) = spawned.Value;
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
        var uidsWithBudget = covMap[m.Id].Select(u => $"{u}\u001f{(int)Math.Clamp(4.0 * caseMs.GetValueOrDefault(u) + 500, 1000, tmo)}");
        string? res;
        try
        {
            await wp.StandardInput.WriteLineAsync($"RUN {m.Id} {tmo} {inact} {BudgetCeiling(m)}\t{string.Join("\t", uidsWithBudget)}");
            await wp.StandardInput.FlushAsync();
            res = prg
                ? await ReadResRolling(wp, $"RES {m.Id} ", tmo + 1500, inact + 1500)
                : await ReadUntil(wp, $"RES {m.Id} ", tmo + 1500);   // outer = budget + grace
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The worker died mid-flight (broken pipe on the RUN send, or its stdout closed) —
            // a mutant that crashed the host, or a host killed out from under us. Treat exactly
            // like a non-response: the null path below hard-kills + respawns instead of letting
            // an unhandled broken-pipe abort the whole sweep.
            res = null;
        }
        t.Stop();
        m.TestMillis = t.ElapsedMilliseconds;
        if (res is null)
        {
            // truly stuck past cancellation -> killed; hard-kill + respawn.
            m.Status = MutantStatus.Killed;
            Interlocked.Increment(ref crashKilled);
            hardKills.Add((m, BudgetCeiling(m)));
            ui.WarmFinished(lane, m, coopTimeout: false, hardKill: true);
            ui.Respawn(lane);
            try
            {
                wp.Kill(true);
            }
            catch { }
            spawned = await Spawn();
            if (spawned is null)
            {
                return;
            }

            (wp, prg, _) = spawned.Value;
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

        m.Status = (int.Parse(f[3]) > 0 || cancelled) ? MutantStatus.Killed : MutantStatus.Survived;
        ui.WarmFinished(lane, m, cancelled, hardKill: false);
    }
    try
    {
        await wp.StandardInput.WriteLineAsync("BYE");
        wp.WaitForExit(2000);
    }
    catch { }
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
var coldGate = new SemaphoreSlim(workers);
var coldTask = Task.WhenAll(cold.Select(async m =>
{
    await coldGate.WaitAsync();
    try
    {
        ui.ColdStarted(m);
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add(tests);
        if (testClass is not null)
        {
            foreach (var a in ColdFilterArgs(testDir, testClass))
            {
                psi.ArgumentList.Add(a);
            }
        }

        psi.Environment["MUTANT_ACTIVE_ID"] = m.Id.ToString();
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
        catch (OperationCanceledException) { try { cp.Kill(true); } catch { } m.Status = MutantStatus.Killed; }
        await Task.WhenAll(so, se);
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
if (OptS("--json", config.Json) is { } jf) { File.WriteAllText(jf, ReportSchema.BuildReport(catalog, coveredBy: covMap)); ui.Report($"  Stryker JSON: {jf}"); }
if (OptS("--html", config.Html) is { } hf) { File.WriteAllText(hf, MutantPresenter.RenderHtml(catalog, targetFileName)); ui.Report($"  HTML report: {hf}"); }
return denom > 0 && survived == 0 ? 0 : (survived > 0 ? 2 : 0);

// ---------------------------------------------------------------------------
// Instrumentation: build the target project through the csc wrapper, which does a
// type-aware Roslyn schemata rewrite and emits a mutant catalog. The produced
// assembly references the real Mutato.Runtime (shared ActiveId/Hit state), so the
// coverage / warm / cold / report pipeline all key off the same mutant ids.
IReadOnlyList<Mutant> InstrumentFromSource(string proj, string projTf, string? typeFilter, string outTarget, string outFileName)
{
    var catFile = Path.GetTempFileName();
    Say($"  source-rewrite: building {Path.GetFileName(proj)} ({projTf}) via csc-mutato …");
    var bsw = Stopwatch.StartNew();
    var env = new Dictionary<string, string>
    {
        ["CSC_MUT_CATALOG"] = catFile,
        // Scope the rewrite to the target assembly — MSBuild flows CscToolPath to
        // dependency projects too, and their mutants would be phantoms (baked into
        // assemblies the runner never swaps in).
        ["CSC_MUT_ONLY"] = outFileName,
    };
    if (typeFilter is not null)
    {
        env["CSC_MUT_FILTER"] = typeFilter;
    }

    if (numericLiterals)
    {
        env["CSC_MUT_NUMERIC"] = "1";
    }

    if (dataDetail)
    {
        env["CSC_MUT_DATA_DETAIL"] = "1";
    }

    BuildViaWrapper(proj, projTf, env, noIncremental: true);

    // Copy the freshly-built instrumented assembly over the test dir's copy.
    var built = GetProp(proj, projTf, "TargetPath");
    File.Copy(built, outTarget, overwrite: true);
    var builtPdb = Path.ChangeExtension(built, ".pdb");
    if (File.Exists(builtPdb))
    {
        File.Copy(builtPdb, Path.ChangeExtension(outTarget, ".pdb"), overwrite: true);
    }

    Say($"  instrumented in {bsw.Elapsed.TotalSeconds:F1}s -> {Path.GetFileName(outTarget)}");

    return LoadCatalog(catFile);
}

IReadOnlyList<Mutant> LoadCatalog(string catFile)
{
    var raw = JsonSerializer.Deserialize<List<WrapMutant>>(File.ReadAllText(catFile))!;
    return raw.Select(w => new Mutant
    {
        Id = w.Id,
        DeclaringType = w.DeclaringType,
        MethodName = w.MethodName,
        Operator = w.Category,
        Symbol = w.Symbol,
        Replacement = w.Replacement,
        IsData = w.Data,
        Source = new SourceInfo(w.File, w.StartLine, w.StartColumn, w.EndLine, w.EndColumn, w.LineText)
    }).ToList();
}

// Plain (incremental) build — used for the TEST project, which is never instrumented.
void Build(string proj, string projTf)
{
    var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var a in new[] { "build", proj, "-c", "Debug", "-f", projTf })
    {
        psi.ArgumentList.Add(a);
    }

    var bp = Process.Start(psi)!;
    var bout = bp.StandardOutput.ReadToEndAsync();
    var berr = bp.StandardError.ReadToEndAsync();
    bp.WaitForExit();
    if (bp.ExitCode != 0)
    {
        Console.Error.WriteLine(bout.Result);
        Console.Error.WriteLine(berr.Result);
        Console.Error.WriteLine($"build failed: {proj}");
        Environment.Exit(1);
    }
}

// One MSBuild invocation with csc redirected through csc-mutato. The wrapper's
// behaviour (mutate / passthrough) is controlled entirely by env vars.
// noIncremental forces every project in the graph to recompile — needed when
// building the TARGET project alone (its up-to-date obj would skip Csc and yield
// no mutants); the single-pass tests build instead forces just the target by
// deleting its obj assembly, keeping the rest of the graph incremental.
void BuildViaWrapper(string proj, string projTf, Dictionary<string, string> extraEnv, bool noIncremental)
{
    var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var a in new[] { "build", proj, "-c", "Debug", "-f", projTf,
        $"/p:CscToolPath={Path.GetDirectoryName(wrapperExe)}", "/p:CscToolExe=" + Path.GetFileName(wrapperExe),
        "/p:UseSharedCompilation=false" })
    {
        psi.ArgumentList.Add(a);
    }

    if (noIncremental)
    {
        psi.ArgumentList.Add("--no-incremental");
    }

    psi.Environment["CSC_REAL_HOST"] = dotnet;
    psi.Environment["CSC_REAL_DLL"] = cscDll;
    // No CSC_MUT_RUNTIME: with it unset the wrapper INJECTS the runtime source into the
    // target (self-contained) rather than /reference-ing a shared Mutato.Runtime.dll.
    foreach (var (k, v) in extraEnv)
    {
        psi.Environment[k] = v;
    }

    var bp = Process.Start(psi)!;
    var bout = bp.StandardOutput.ReadToEndAsync();
    var berr = bp.StandardError.ReadToEndAsync();
    bp.WaitForExit();
    if (bp.ExitCode != 0)
    {
        Console.Error.WriteLine(bout.Result);
        Console.Error.WriteLine(berr.Result);
        Console.Error.WriteLine($"build failed: {proj}");
        Environment.Exit(1);
    }
}

// The csc-mutato wrapper ships beside the CLI (a project reference drops the apphost +
// runtimeconfig into our output dir); --wrapper overrides for development.
string ResolveWrapper(string? overridePath)
{
    var exe = OperatingSystem.IsWindows() ? "csc-mutato.exe" : "csc-mutato";
    var p = overridePath is null ? Path.Combine(AppContext.BaseDirectory, exe)
        : Directory.Exists(overridePath) ? Path.Combine(overridePath, exe) : overridePath;
    if (!File.Exists(p))
    {
        Console.Error.WriteLine($"csc-mutato not found: {p}");
        Environment.Exit(1);
    }
    return p;
}

// A project's TFMs: TargetFramework (single) or TargetFrameworks (multi).
string[] DetectTfms(string proj)
{
    var one = GetProp(proj, null, "TargetFramework");
    if (one.Length > 0)
    {
        return [one];
    }

    var many = GetProp(proj, null, "TargetFrameworks")
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (many.Length == 0)
    {
        Console.Error.WriteLine($"could not detect a TargetFramework for {proj}");
        Environment.Exit(1);
    }
    return many;
}

// Pick which TFM to build: match the test assembly's runtime major when known,
// else the newest modern (netN.M) entry, else the first.
string PickTf(string[] tfms, string? testsDll)
{
    if (tfms.Length == 1)
    {
        return tfms[0];
    }

    static (int, int)? Ver(string tfm)
    {
        var m = Regex.Match(tfm, @"^net(\d+)\.(\d+)$");
        return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;
    }

    // The warm host loads the test assembly AND the instrumented target IN-PROCESS on
    // THIS runtime (mutato is spawned as `dotnet exec Mutato.Cli.dll --worker`). A runtime
    // cannot load an assembly built for a newer major (net10 can't resolve net11's
    // System.Runtime). So never pick a TFM whose major exceeds the host runtime major —
    // e.g. a net11-preview SDK is installed but the picked TFM must stay <= net10.
    var hostMajor = Environment.Version.Major;
    var loadable = tfms.Where(t => Ver(t) is { } v && v.Item1 <= hostMajor).ToArray();
    if (loadable.Length > 0 && loadable.Length != tfms.Count(t => Ver(t) is not null))
    {
        var dropped = tfms.Where(t => Ver(t) is { } v && v.Item1 > hostMajor);
        Say($"  ! skipping TFM(s) newer than the net{hostMajor} host runtime: {string.Join(", ", dropped)}");
    }
    var pool = loadable.Length > 0 ? loadable : tfms;

    if (testsDll is not null && Path.ChangeExtension(testsDll, ".runtimeconfig.json") is { } rc && File.Exists(rc))
    {
        try
        {
            var ro = JsonNode.Parse(File.ReadAllText(rc))?["runtimeOptions"];
            var ver = ro?["framework"]?["version"]?.GetValue<string>()
                ?? ro?["frameworks"]?[0]?["version"]?.GetValue<string>();
            if (ver is not null && int.TryParse(ver.Split('.')[0], out var major)
                && pool.Where(t => Ver(t)?.Item1 == major).OrderBy(Ver).LastOrDefault() is { } match)
            {
                return match;
            }
        }
        catch { /* fall through to newest */ }
    }

    return pool.Where(t => Ver(t) is not null).OrderBy(Ver).LastOrDefault() ?? pool[0];
}

string GetProp(string proj, string? projTf, string name)
{
    var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, UseShellExecute = false };
    foreach (var a in new[] { "msbuild", proj, $"-getProperty:{name}", "-p:Configuration=Debug", "-nologo" })
    {
        psi.ArgumentList.Add(a);
    }

    if (projTf is not null)
    {
        psi.ArgumentList.Add($"-p:TargetFramework={projTf}");
    }

    var p = Process.Start(psi)!;
    var outp = p.StandardOutput.ReadToEnd().Trim();
    p.WaitForExit();
    return outp;
}

// Several properties in ONE msbuild evaluation (~1s each, so batching matters).
// With multiple -getProperty names msbuild prints JSON: {"Properties":{"A":"…"}}.
string[] GetProps(string proj, string? projTf, params string[] names)
{
    var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, UseShellExecute = false };
    foreach (var a in new[] { "msbuild", proj, $"-getProperty:{string.Join(',', names)}", "-p:Configuration=Debug", "-nologo" })
    {
        psi.ArgumentList.Add(a);
    }

    if (projTf is not null)
    {
        psi.ArgumentList.Add($"-p:TargetFramework={projTf}");
    }

    var p = Process.Start(psi)!;
    var outp = p.StandardOutput.ReadToEnd().Trim();
    p.WaitForExit();
    var props = JsonNode.Parse(outp)?["Properties"];
    return names.Select(n => props?[n]?.GetValue<string>() ?? "").ToArray();
}

// Locate the running SDK's real csc: <dotnet root>/sdk/<newest>/Roslyn/bincore/csc.dll.
static (string dotnet, string cscDll) FindCsc()
{
    var roots = new[] { Environment.GetEnvironmentVariable("DOTNET_ROOT"), "/usr/local/share/dotnet", "/usr/share/dotnet" }
        .Where(r => r is not null && Directory.Exists(r)).Select(r => r!);
    foreach (var root in roots)
    {
        var sdks = Path.Combine(root, "sdk");
        if (!Directory.Exists(sdks))
        {
            continue;
        }

        var csc = Directory.GetDirectories(sdks)
            .OrderBy(d => Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : new Version(0, 0))
            .Select(d => Path.Combine(d, "Roslyn", "bincore", "csc.dll")).LastOrDefault(File.Exists);
        var dn = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        if (csc is not null && File.Exists(dn))
        {
            return (dn, csc);
        }
    }
    throw new InvalidOperationException("could not locate real csc.dll under the .NET SDK");
}

record WrapMutant(int Id, string DeclaringType, string MethodName, string Category, string Symbol, string Replacement,
    string File, int StartLine, int StartColumn, int EndLine, int EndColumn, string LineText, bool Data = false);
