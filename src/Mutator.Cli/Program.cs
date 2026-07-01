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
    // anything else goes through the framework-agnostic MTP host (TUnit, ...).
    var hostKind = Arg("--host") ?? (File.Exists(Path.Combine(wDir, "xunit.v3.core.dll")) ? "xunit" : "mtp");
    if (hostKind == "mtp") await MtpWorker.Run(wTests, Arg("--test-class"));
    else await XunitV3Worker.Run(wTests, Arg("--test-class"));
    return 0;
}

// ---- ORCHESTRATOR ----------------------------------------------------------
var project = Arg("--project") ?? Arg("--source-project");
var tests = Arg("--tests");
var testsProject = Arg("--tests-project");
if (Flag("--help") || project is null || (tests is null && testsProject is null))
{
    Console.WriteLine("""
        mutate — mutation testing via type-aware source rewrite (csc-mut)

          --project <csproj>        project to mutate (required)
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
          --host <xunit|mtp>        warm-host flavour (default: auto-detect) —
                                    xunit = in-process xUnit v3 host, mtp = framework-
                                    agnostic Microsoft.Testing.Platform host (xUnit v3,
                                    TUnit, ...). Auto picks xunit for xUnit v3 targets,
                                    mtp for everything else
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
var testClass = Arg("--test-class");
var filter = Arg("--filter");
int workers = int.TryParse(Arg("--workers") ?? Arg("-w"), out var wn) ? wn : Math.Max(1, Environment.ProcessorCount - 1);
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
var tf = Arg("--tf") ?? PickTf(DetectTfms(project), tests);
var targetFileName = GetProp(project, tf, "TargetFileName");
if (targetFileName.Length == 0) { Console.Error.WriteLine($"could not resolve TargetFileName for {project} ({tf})"); return 1; }
var target = Path.GetFullPath(Arg("--target") ?? Path.Combine(testDir, targetFileName));
IReadOnlyList<Mutant> catalog = InstrumentFromSource(project, tf, filter, target, targetFileName);

// Make our runtime resolvable for the cold subprocess (deps.json + beside the dll).
// (If the test project references Mutator.Testing, that and its Mutator.Runtime dep
// are already in its output + deps.json; the copy/patch below is an idempotent no-op
// beyond pinning the runtime to the host's build.)
File.Copy(runtimeDll, Path.Combine(testDir, "Mutator.Runtime.dll"), overwrite: true);
PatchDepsJson(Path.ChangeExtension(tests, ".deps.json"), Path.GetFileNameWithoutExtension(tests), ["Mutator.Runtime"]);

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
    if (Arg("--host") is { } host) { psi.ArgumentList.Add("--host"); psi.ArgumentList.Add(host); }
    if (testClass is not null) { psi.ArgumentList.Add("--test-class"); psi.ArgumentList.Add(testClass); }
    psi.Environment["TESTINGPLATFORM_TELEMETRY_OPTOUT"] = "1";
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
int ceilingMs = (int.TryParse(Arg("--timeout"), out var ts) ? ts : 10) * 1000;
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
Say($"  score     : {(denom == 0 ? 0 : 100.0 * killed / denom):F1}% (covered)");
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
if (Arg("--json") is { } jf) { File.WriteAllText(jf, ReportSchema.BuildReport(catalog, coveredBy: covMap)); Say($"  Stryker JSON: {jf}"); }
if (Arg("--html") is { } hf) { File.WriteAllText(hf, MutantPresenter.RenderHtml(catalog, Path.GetFileName(target))); Say($"  HTML report: {hf}"); }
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
    if (Flag("--numeric-literals")) env["CSC_MUT_NUMERIC"] = "1";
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
