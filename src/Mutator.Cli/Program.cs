using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mutator;
using Mutator.Cli;

// ============================================================================
// mutate — a source-rewrite mutation tester (warm in-process runners).
//   Build the target project through the bundled csc-mut compiler wrapper — a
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
    // Resolver must be installed before the worker types JIT (they reference the
    // framework/platform assemblies that live beside the test assembly).
    AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
    {
        var name = new AssemblyName(e.Name).Name!;
        if (name == "Mutator.Runtime") return typeof(MutantContext).Assembly;
        var p = Path.Combine(wDir, name + ".dll");
        return File.Exists(p) ? Assembly.LoadFrom(p) : null;
    };
    // Host selection: explicit --host wins; otherwise auto — xUnit v3 targets use the
    // battle-tested in-process host (it also cancels cooperatively, which MTP can't),
    // anything else goes through the framework-agnostic MTP host (TUnit, ...). The direct
    // TUnit host (tunit-direct) is opt-in only: it's the fastest per-RUN but falls back to
    // MTP for anything it can't host faithfully (data sources, hooks, injection).
    var hostKind = Arg("--host") ?? (File.Exists(Path.Combine(wDir, "xunit.v3.core.dll")) ? "xunit" : "mtp");
    if (hostKind == "tunit-direct") await TUnitDirectWorker.Run(wTests, Arg("--test-class"));
    else if (hostKind == "mtp") await MtpWorker.Run(wTests, Arg("--test-class"));
    else await XunitV3Worker.Run(wTests, Arg("--test-class"));
    return 0;
}

// ---- INIT VERB --------------------------------------------------------------
// `mutate init` — one-command repo setup: hooks package + config + CI tool hint.
if (args.Length > 0 && args[0] == "init")
    return InitCommand.Run(args, Directory.GetCurrentDirectory());

// ---- ORCHESTRATOR ----------------------------------------------------------
// Config: ./mutation-config.json (or --config <file>). CLI flags override it.
var cwd = Directory.GetCurrentDirectory();
var config = MutationConfig.Load(Arg("--config"), cwd, out var configPath);
if (configPath is not null) Console.WriteLine($"  config: {Path.GetRelativePath(cwd, configPath)}");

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
        mutate — mutation testing via type-aware source rewrite (csc-mut)

        First time in a repo?  `mutate init` adds the DotNetMutate.Testing hooks
        package to the test project and writes a starter mutation-config.json
        (`mutate init --help` for its options).

        With no --project/--tests, reads ./mutation-config.json if present, else
        auto-discovers a target/test project pair under the current directory
        (preferring test projects that reference DotNetMutate.Testing).

          --config <file>           config file (default: ./mutation-config.json);
                                    CLI flags below override its values
          --project <csproj>        project to mutate (config/auto-discovered if omitted)
          --tests <tests.dll>       test assembly that exercises it
          --tests-project <csproj>  OR build (incrementally) + locate the test assembly
                                    from its project

        Cooperative hooks (optional): reference the Mutator.Testing library from the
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
          --baseline-only           instrument + baseline, then stop
          --json <file>             write a Stryker-schema mutation report
          --html <file>             write a self-contained HTML report
          --wrapper <path>          csc-mut override (default: bundled beside mutate)

        e.g.  mutate --project src/Polly.Core/Polly.Core.csproj \
                     --tests-project test/Polly.Core.Tests/Polly.Core.Tests.csproj \
                     --filter Polly.Retry.RetryHelper -w 4
        """);
    return project is null || (tests is null && testsProject is null) ? 1 : 0;
}

project = Path.GetFullPath(project);
if (!File.Exists(project)) { Console.Error.WriteLine($"project not found: {project}"); return 1; }
var (dotnet, cscDll) = FindCsc();
var wrapperExe = ResolveWrapper(Arg("--wrapper"));
var runtimeDll = Path.Combine(AppContext.BaseDirectory, "Mutator.Runtime.dll");
var testClass = OptS("--test-class", config.TestClass);
var filter = OptS("--filter", config.Filter);
// "auto"/unset → let the worker auto-detect the host; an explicit value is passed through.
var host = OptS("--host", config.Host) is { } hv && hv != "auto" ? hv : null;
bool numericLiterals = Flag("--numeric-literals") || (config.NumericLiterals ?? false);
int workers = int.TryParse(Arg("--workers") ?? Arg("-w"), out var wn) ? wn : (config.Workers ?? Math.Max(1, Environment.ProcessorCount - 1));
var self = Assembly.GetEntryAssembly()!.Location;
void Say(string s) => Console.WriteLine(s);
var sw = Stopwatch.StartNew();

// 1a. Test assembly. Given directly, or located from the test project after a plain
//     (incremental) build. Cooperative hooks are the TEST AUTHOR's opt-in: reference
//     the optional Mutator.Testing library and call MutationTesting.Report/Checkpoint
//     (or MutationTimeGuard.Wrap for TimeProviders) from your own test adapters — the
//     library is inert under a normal test run.
if (testsProject is not null)
{
    testsProject = Path.GetFullPath(testsProject);
    if (!File.Exists(testsProject)) { Console.Error.WriteLine($"tests project not found: {testsProject}"); return 1; }
    var testsTf = PickTf(DetectTfms(testsProject), null);
    Say($"  tests: building {Path.GetFileName(testsProject)} ({testsTf}) …");
    var tsw = Stopwatch.StartNew();
    Build(testsProject, testsTf);
    tests = GetProp(testsProject, testsTf, "TargetPath");
    Say($"  tests built in {tsw.Elapsed.TotalSeconds:F1}s -> {Path.GetFileName(tests)}");
}
tests = Path.GetFullPath(tests!);
if (!File.Exists(tests)) { Console.Error.WriteLine($"tests not found: {tests}"); return 1; }
var testDir = Path.GetDirectoryName(tests)!;

// 1b. Instrument the target: build the project through the wrapper (type-aware
//     Roslyn schemata + compile-error backstop + loop/recursion guards), then
//     swap the instrumented assembly into the test directory.
var tf = OptS("--tf", config.Tf) ?? PickTf(DetectTfms(project), tests);
var targetFileName = GetProp(project, tf, "TargetFileName");
if (targetFileName.Length == 0) { Console.Error.WriteLine($"could not resolve TargetFileName for {project} ({tf})"); return 1; }
var target = Path.GetFullPath(Arg("--target") ?? Path.Combine(testDir, targetFileName));
IReadOnlyList<Mutant> catalog = InstrumentFromSource(project, tf, filter, target, targetFileName);

// Make our runtime resolvable for the cold subprocess (deps.json + beside the dll).
// The clean path: the test project references the DotNetMutate.Testing package, so
// Mutator.Runtime is already in its output + deps.json — we only overwrite the DLL
// to pin it to the host's build (the instrumented target was compiled against it).
// The patch below is the fallback for projects WITHOUT the package; skipping it when
// the entry exists also avoids a duplicate Mutator.Runtime library in deps.json.
var depsPath = Path.ChangeExtension(tests, ".deps.json");
File.Copy(runtimeDll, Path.Combine(testDir, "Mutator.Runtime.dll"), overwrite: true);
if (!DepsJsonListsAssembly(depsPath, "Mutator.Runtime.dll"))
    PatchDepsJson(depsPath, Path.GetFileNameWithoutExtension(tests), ["Mutator.Runtime"]);

var cold = catalog.Where(m => m.MethodName == ".cctor").ToList();
var warm = catalog.Where(m => m.MethodName != ".cctor").ToList();
Say($"mutate: {catalog.Count} mutants ({catalog.Count(m => m.Source is not null)} source-mapped) " +
    $"in {(filter ?? "all types")} — {warm.Count} warm, {cold.Count} cold(.cctor), {workers} workers");

// --- worker plumbing --------------------------------------------------------
ProcessStartInfo WorkerPsi()
{
    var psi = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    psi.ArgumentList.Add("exec"); psi.ArgumentList.Add(self);
    psi.ArgumentList.Add("--worker"); psi.ArgumentList.Add("--tests"); psi.ArgumentList.Add(tests);
    if (host is not null) { psi.ArgumentList.Add("--host"); psi.ArgumentList.Add(host); }
    if (testClass is not null) { psi.ArgumentList.Add("--test-class"); psi.ArgumentList.Add(testClass); }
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
        if (await Task.WhenAny(read, Task.Delay(timeoutMs)) != read) return null;
        var l = await read;
        if (l is null) return null;
        if (l.StartsWith(prefix)) return l;
    }
}
async Task<Process?> Spawn()
{
    var wp = Process.Start(WorkerPsi())!;
    _ = Task.Run(() => wp.StandardError.ReadToEnd());
    return await ReadUntil(wp, "READY", 120000) is null ? null : wp;
}

// 2. Coverage pass (one worker): baseline + which tests cover each mutant.
var covProc = await Spawn();
if (covProc is null) { Console.Error.WriteLine("worker failed to start"); return 1; }
var covFile = Path.GetTempFileName();
await covProc.StandardInput.WriteLineAsync($"COVER {covFile}"); await covProc.StandardInput.FlushAsync();
var cov = (await ReadUntil(covProc, "COVERED ", 300000))?.Split(' ');
try { await covProc.StandardInput.WriteLineAsync("BYE"); covProc.WaitForExit(2000); } catch { }
if (cov is null) { Console.Error.WriteLine("coverage pass crashed"); return 1; }
if (cov[3] != "0") Say($"  ! baseline NOT green: {cov[2]} passed, {cov[3]} failed — results unreliable");
else Say($"  baseline green ({cov[2]} tests)");

if (Flag("--baseline-only"))
{
    if (File.Exists(covFile + ".fail"))
    {
        Say("  first baseline failures (instrumentation is not behaviour-preserving here):");
        foreach (var l in File.ReadLines(covFile + ".fail").Take(15)) Say("    " + l);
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
    foreach (var l in File.ReadLines(covFile + ".time"))
    {
        var sp = l.Split('\t');
        if (sp.Length == 2 && double.TryParse(sp[1], out var ms)) caseMs[sp[0]] = ms;
    }
// Per-test max magnitude reported through the cooperative budget guard — only present
// when the tests route through an adapter (e.g. the auto-wrapped GuardedTimeProvider).
// Turned into a per-mutant ceiling so a mutant that inflates an operation is killed at
// the report site (no hang, no respawn) instead of at the outer timeout.
var caseBudget = new Dictionary<string, double>();
if (File.Exists(covFile + ".budget"))
    foreach (var l in File.ReadLines(covFile + ".budget"))
    {
        var sp = l.Split('\t');
        if (sp.Length == 2 && double.TryParse(sp[1], out var v)) caseBudget[sp[0]] = v;
    }
if (caseBudget.Count > 0)
    Say($"  budget guard armed: {caseBudget.Count} tests reported a baseline magnitude (max {caseBudget.Values.Max():F0})"
        + (caseBudget.Count <= 3 ? $" [{string.Join(" | ", caseBudget.Keys.Select(k => k.Length > 60 ? k[..60] : k))}]" : ""));
var warmCovered = new List<Mutant>();
foreach (var m in warm)
    if (covMap.TryGetValue(m.Id, out var u) && u.Length > 0) { m.CoveringTests = u.Length; warmCovered.Add(m); }
    else m.Status = MutantStatus.NoCoverage;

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
// Per-mutant budget ceiling = k× the largest magnitude any covering test legitimately
// reported (baseline). 0 when no covering test reported one (no adapter installed) — the
// worker then leaves the budget guard off. Floored so small-magnitude tests still get
// headroom; unbounded above (a legit large magnitude must not be false-killed).
int BudgetCeiling(Mutant m)
{
    double max = covMap[m.Id].Select(u => caseBudget.GetValueOrDefault(u)).DefaultIfEmpty(0).Max();
    return max <= 0 ? 0 : (int)Math.Max(50, 8.0 * max);
}
var queue = new ConcurrentQueue<Mutant>(warmCovered);
long warmMs = 0; int timeoutKilled = 0, crashKilled = 0, respawns = 0, done = 0;
var hardKills = new ConcurrentBag<(Mutant m, int ceiling)>();
async Task Drive()
{
    var wp = await Spawn();
    if (wp is null) return;
    while (queue.TryDequeue(out var m))
    {
        var tmo = AdaptiveMs(m);
        var t = Stopwatch.StartNew();
        await wp.StandardInput.WriteLineAsync($"RUN {m.Id} {tmo} {BudgetCeiling(m)}\t{string.Join("\t", covMap[m.Id])}");
        await wp.StandardInput.FlushAsync();
        var res = await ReadUntil(wp, $"RES {m.Id} ", tmo + 1500);   // outer = budget + grace
        t.Stop();
        Interlocked.Increment(ref done);
        if (res is null)
        {
            // truly stuck past cancellation -> killed; hard-kill + respawn.
            m.Status = MutantStatus.Killed; Interlocked.Increment(ref crashKilled);
            hardKills.Add((m, BudgetCeiling(m)));
            try { wp.Kill(true); } catch { }
            wp = await Spawn(); if (wp is null) return;
            Interlocked.Increment(ref respawns);
            continue;
        }
        Interlocked.Add(ref warmMs, t.ElapsedMilliseconds);
        var f = res.Split(' ');
        bool cancelled = f.Length > 4 && f[4] == "1";   // cooperative timeout (worker still alive)
        if (cancelled) Interlocked.Increment(ref timeoutKilled);
        m.Status = (int.Parse(f[3]) > 0 || cancelled) ? MutantStatus.Killed : MutantStatus.Survived;
    }
    try { await wp.StandardInput.WriteLineAsync("BYE"); wp.WaitForExit(2000); } catch { }
}
using var progCts = new CancellationTokenSource();
var progSw = Stopwatch.StartNew();
var progress = Task.Run(async () =>
{
    while (!progCts.IsCancellationRequested)
    {
        try { await Task.Delay(5000, progCts.Token); } catch { break; }
        Console.Error.WriteLine($"  … {done}/{warmCovered.Count} mutants  ({progSw.Elapsed.TotalSeconds:F0}s, {timeoutKilled} coop-timeout, {crashKilled} hard-kill, {respawns} respawn)");
    }
});
await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Drive()));
progCts.Cancel(); try { await progress; } catch { }

// 4. Cold phase: .cctor mutants each in a fresh test process (also parallel).
var coldGate = new SemaphoreSlim(workers);
await Task.WhenAll(cold.Select(async m =>
{
    await coldGate.WaitAsync();
    try
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("exec"); psi.ArgumentList.Add(tests);
        if (testClass is not null) { psi.ArgumentList.Add("-class"); psi.ArgumentList.Add(testClass); }
        psi.Environment["MUTANT_ACTIVE_ID"] = m.Id.ToString();
        psi.Environment["DiffEngine_Disabled"] = "true";
        psi.Environment["Verify_DisableClipboard"] = "true";
        using var cp = Process.Start(psi)!;
        var so = cp.StandardOutput.ReadToEndAsync(); var se = cp.StandardError.ReadToEndAsync();
        if (!cp.WaitForExit(120000)) { try { cp.Kill(true); } catch { } m.Status = MutantStatus.Killed; }
        else m.Status = cp.ExitCode != 0 ? MutantStatus.Killed : MutantStatus.Survived;
        await Task.WhenAll(so, se);
    }
    finally { coldGate.Release(); }
}));
sw.Stop();

// 5. Report.
int killed = catalog.Count(m => m.Status is MutantStatus.Killed);
int survived = catalog.Count(m => m.Status == MutantStatus.Survived);
int nocov = catalog.Count(m => m.Status == MutantStatus.NoCoverage);
int denom = killed + survived;
Say("");
Say($"  mutants   : {catalog.Count}   killed {killed} (timeout: {timeoutKilled} coop + {crashKilled} hard-kill)   survived {survived}   no-coverage {nocov}");
double score = denom == 0 ? 0 : 100.0 * killed / denom;
Say($"  score     : {score:F1}% (covered)");
if (config.Thresholds is { } th)
{
    // Report the standing vs configured thresholds. Turning this into a non-zero
    // exit-code gate (--threshold-break) is Milestone 2.
    var status = th.Break is { } b && score < b ? $"below break ({b}%)"
        : th.High is { } hi && score >= hi ? $"at/above high ({hi}%)"
        : "ok";
    Say($"  threshold : {status}");
}
Say($"  workers   : {workers} ({respawns} respawn),  warm {warmCovered.Count} covered @ ~{(warmCovered.Count > crashKilled ? warmMs / Math.Max(1, warmCovered.Count - crashKilled) : 0)} ms/mutant,  cold {cold.Count}");
Say($"  wall time : {sw.Elapsed.TotalSeconds:F1}s");
if (!hardKills.IsEmpty)
    Say($"  hard-kill tail: {hardKills.Count(h => h.ceiling == 0)} unguarded (covering tests reported no budget baseline), " +
        $"{hardKills.Count(h => h.ceiling > 0)} guarded but under the ceiling");

var survivors = catalog.Where(m => m.Status == MutantStatus.Survived).ToList();
if (survivors.Count > 0)
{
    Say($"\n  {survivors.Count} surviving mutants (test gaps):");
    Say(MutantPresenter.RenderReport(survivors));
}
if (OptS("--json", config.Json) is { } jf) { File.WriteAllText(jf, ReportSchema.BuildReport(catalog, coveredBy: covMap)); Say($"  Stryker JSON: {jf}"); }
if (OptS("--html", config.Html) is { } hf) { File.WriteAllText(hf, MutantPresenter.RenderHtml(catalog, Path.GetFileName(target))); Say($"  HTML report: {hf}"); }
return denom > 0 && survived == 0 ? 0 : (survived > 0 ? 2 : 0);

// ---------------------------------------------------------------------------
// Instrumentation: build the target project through the csc wrapper, which does a
// type-aware Roslyn schemata rewrite and emits a mutant catalog. The produced
// assembly references the real Mutator.Runtime (shared ActiveId/Hit state), so the
// coverage / warm / cold / report pipeline all key off the same mutant ids.
IReadOnlyList<Mutant> InstrumentFromSource(string proj, string projTf, string? typeFilter, string outTarget, string outFileName)
{
    var catFile = Path.GetTempFileName();
    Say($"  source-rewrite: building {Path.GetFileName(proj)} ({projTf}) via csc-mut …");
    var bsw = Stopwatch.StartNew();
    var env = new Dictionary<string, string>
    {
        ["CSC_MUT_CATALOG"] = catFile,
        // Scope the rewrite to the target assembly — MSBuild flows CscToolPath to
        // dependency projects too, and their mutants would be phantoms (baked into
        // assemblies the runner never swaps in).
        ["CSC_MUT_ONLY"] = outFileName,
    };
    if (typeFilter is not null) env["CSC_MUT_FILTER"] = typeFilter;
    if (numericLiterals) env["CSC_MUT_NUMERIC"] = "1";
    BuildViaWrapper(proj, projTf, env);

    // Copy the freshly-built instrumented assembly over the test dir's copy.
    var built = GetProp(proj, projTf, "TargetPath");
    File.Copy(built, outTarget, overwrite: true);
    var builtPdb = Path.ChangeExtension(built, ".pdb");
    if (File.Exists(builtPdb)) File.Copy(builtPdb, Path.ChangeExtension(outTarget, ".pdb"), overwrite: true);
    Say($"  instrumented in {bsw.Elapsed.TotalSeconds:F1}s -> {Path.GetFileName(outTarget)}");

    var raw = JsonSerializer.Deserialize<List<WrapMutant>>(File.ReadAllText(catFile))!;
    return raw.Select(w => new Mutant
    {
        Id = w.Id, DeclaringType = w.DeclaringType, MethodName = w.MethodName,
        Operator = w.Category, Symbol = w.Symbol, Replacement = w.Replacement,
        Source = new SourceInfo(w.File, w.StartLine, w.StartColumn, w.EndLine, w.EndColumn, w.LineText)
    }).ToList();
}

// Plain (incremental) build — used for the TEST project, which is never instrumented.
void Build(string proj, string projTf)
{
    var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var a in new[] { "build", proj, "-c", "Debug", "-f", projTf }) psi.ArgumentList.Add(a);
    var bp = Process.Start(psi)!;
    var bout = bp.StandardOutput.ReadToEndAsync(); var berr = bp.StandardError.ReadToEndAsync();
    bp.WaitForExit();
    if (bp.ExitCode != 0)
    {
        Console.Error.WriteLine(bout.Result); Console.Error.WriteLine(berr.Result);
        Console.Error.WriteLine($"build failed: {proj}"); Environment.Exit(1);
    }
}

// One MSBuild invocation with csc redirected through csc-mut. The wrapper's
// behaviour (mutate / passthrough) is controlled entirely by env vars.
void BuildViaWrapper(string proj, string projTf, Dictionary<string, string> extraEnv)
{
    var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var a in new[] { "build", proj, "-c", "Debug", "-f", projTf,
        $"/p:CscToolPath={Path.GetDirectoryName(wrapperExe)}", "/p:CscToolExe=" + Path.GetFileName(wrapperExe),
        "/p:UseSharedCompilation=false", "--no-incremental" }) psi.ArgumentList.Add(a);
    psi.Environment["CSC_REAL_HOST"] = dotnet;
    psi.Environment["CSC_REAL_DLL"] = cscDll;
    psi.Environment["CSC_MUT_RUNTIME"] = runtimeDll;
    foreach (var (k, v) in extraEnv) psi.Environment[k] = v;
    var bp = Process.Start(psi)!;
    var bout = bp.StandardOutput.ReadToEndAsync(); var berr = bp.StandardError.ReadToEndAsync();
    bp.WaitForExit();
    if (bp.ExitCode != 0)
    {
        Console.Error.WriteLine(bout.Result); Console.Error.WriteLine(berr.Result);
        Console.Error.WriteLine($"build failed: {proj}"); Environment.Exit(1);
    }
}

// The csc-mut wrapper ships beside the CLI (a project reference drops the apphost +
// runtimeconfig into our output dir); --wrapper overrides for development.
string ResolveWrapper(string? overridePath)
{
    var exe = OperatingSystem.IsWindows() ? "csc-mut.exe" : "csc-mut";
    var p = overridePath is null ? Path.Combine(AppContext.BaseDirectory, exe)
        : Directory.Exists(overridePath) ? Path.Combine(overridePath, exe) : overridePath;
    if (!File.Exists(p)) { Console.Error.WriteLine($"csc-mut not found: {p}"); Environment.Exit(1); }
    return p;
}

// A project's TFMs: TargetFramework (single) or TargetFrameworks (multi).
string[] DetectTfms(string proj)
{
    var one = GetProp(proj, null, "TargetFramework");
    if (one.Length > 0) return [one];
    var many = GetProp(proj, null, "TargetFrameworks")
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (many.Length == 0) { Console.Error.WriteLine($"could not detect a TargetFramework for {proj}"); Environment.Exit(1); }
    return many;
}

// Pick which TFM to build: match the test assembly's runtime major when known,
// else the newest modern (netN.M) entry, else the first.
string PickTf(string[] tfms, string? testsDll)
{
    if (tfms.Length == 1) return tfms[0];
    static (int, int)? Ver(string tfm)
    {
        var m = Regex.Match(tfm, @"^net(\d+)\.(\d+)$");
        return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;
    }
    if (testsDll is not null && Path.ChangeExtension(testsDll, ".runtimeconfig.json") is { } rc && File.Exists(rc))
        try
        {
            var ro = JsonNode.Parse(File.ReadAllText(rc))?["runtimeOptions"];
            var ver = ro?["framework"]?["version"]?.GetValue<string>()
                ?? ro?["frameworks"]?[0]?["version"]?.GetValue<string>();
            if (ver is not null && int.TryParse(ver.Split('.')[0], out var major)
                && tfms.Where(t => Ver(t)?.Item1 == major).OrderBy(Ver).LastOrDefault() is { } match)
                return match;
        }
        catch { /* fall through to newest */ }
    return tfms.Where(t => Ver(t) is not null).OrderBy(Ver).LastOrDefault() ?? tfms[0];
}

string GetProp(string proj, string? projTf, string name)
{
    var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, UseShellExecute = false };
    foreach (var a in new[] { "msbuild", proj, $"-getProperty:{name}", "-p:Configuration=Debug", "-nologo" })
        psi.ArgumentList.Add(a);
    if (projTf is not null) psi.ArgumentList.Add($"-p:TargetFramework={projTf}");
    var p = Process.Start(psi)!; var outp = p.StandardOutput.ReadToEnd().Trim(); p.WaitForExit();
    return outp;
}

// Locate the running SDK's real csc: <dotnet root>/sdk/<newest>/Roslyn/bincore/csc.dll.
static (string dotnet, string cscDll) FindCsc()
{
    var roots = new[] { Environment.GetEnvironmentVariable("DOTNET_ROOT"), "/usr/local/share/dotnet", "/usr/share/dotnet" }
        .Where(r => r is not null && Directory.Exists(r)).Select(r => r!);
    foreach (var root in roots)
    {
        var sdks = Path.Combine(root, "sdk");
        if (!Directory.Exists(sdks)) continue;
        var csc = Directory.GetDirectories(sdks)
            .OrderBy(d => Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : new Version(0, 0))
            .Select(d => Path.Combine(d, "Roslyn", "bincore", "csc.dll")).LastOrDefault(File.Exists);
        var dn = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        if (csc is not null && File.Exists(dn)) return (dn, csc);
    }
    throw new InvalidOperationException("could not locate real csc.dll under the .NET SDK");
}

// ---------------------------------------------------------------------------
// True when the test app's deps.json already delivers the assembly (i.e. the test
// project references the DotNetMutate.Testing package, whose DotNetMutate.Runtime
// dependency carries it — note the library KEY is the package id, so we look for
// the runtime ASSET by file name across all targets).
static bool DepsJsonListsAssembly(string depsPath, string assemblyFileName)
{
    if (!File.Exists(depsPath)) return false;
    try
    {
        var targets = JsonNode.Parse(File.ReadAllText(depsPath))?["targets"]?.AsObject();
        return targets is not null && targets.Any(t => t.Value?.AsObject()
            .Any(lib => lib.Value?["runtime"]?.AsObject()
                .Any(a => Path.GetFileName(a.Key).Equals(assemblyFileName, StringComparison.OrdinalIgnoreCase)) == true) == true);
    }
    catch { return false; }
}

// Register our runtime assemblies in the test app's deps.json so the framework-
// dependent host (the cold subprocess) adds them to the trusted-platform set.
// Idempotent.
static void PatchDepsJson(string depsPath, string testAsmName, IReadOnlyList<string> libs)
{
    if (!File.Exists(depsPath)) return;
    var root = JsonNode.Parse(File.ReadAllText(depsPath))!.AsObject();
    foreach (var libName in libs)
    {
        var lib = new JsonObject { ["runtime"] = new JsonObject { [libName + ".dll"] = new JsonObject() } };
        foreach (var target in root["targets"]!.AsObject())
        {
            var tobj = target.Value!.AsObject();
            tobj[libName + "/1.0.0"] = lib.DeepClone();
            foreach (var entry in tobj)
                if (entry.Key.StartsWith(testAsmName + "/"))
                {
                    var e = entry.Value!.AsObject();
                    var deps = e["dependencies"]?.AsObject() ?? (JsonObject)(e["dependencies"] = new JsonObject())!;
                    deps[libName] = "1.0.0";
                }
        }
        root["libraries"]!.AsObject()[libName + "/1.0.0"] = new JsonObject { ["type"] = "reference", ["serviceable"] = false, ["sha512"] = "" };
    }
    File.WriteAllText(depsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
}

record WrapMutant(int Id, string DeclaringType, string MethodName, string Category, string Symbol, string Replacement,
    string File, int StartLine, int StartColumn, int EndLine, int EndColumn, string LineText);
