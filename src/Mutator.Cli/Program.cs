using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mono.Cecil;
using Mutator;
using Mutator.Cli;

// ============================================================================
// mutate — a Cecil static-rewrite mutation tester (xUnit v3 warm runner).
//   Instrument a target assembly on disk, then run its tests once per mutant in
//   a pool of warm, coverage-filtered, in-process xUnit v3 hosts — with a cold
//   subprocess for static-ctor mutants and crash-respawn for hard failures.
// This is E19 generalised: target / tests / filters are arguments, not Polly.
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
var target = Arg("--target");
var tests = Arg("--tests");
if (Flag("--help") || target is null || tests is null)
{
    Console.WriteLine("""
        mutate — mutation testing via Cecil static rewrite (xUnit v3)

          --target <assembly.dll>   assembly to mutate / overwrite (required)
          --tests  <tests.dll>      xUnit v3 test assembly that exercises it (required)
          --source-project <csproj> instrument FROM SOURCE via the csc wrapper (Roslyn
                                    type-aware rewrite) instead of the Cecil IL weave
          --tf <tfm>                target framework to build in source mode (default net8.0)
          --wrapper <path>          path to the csc-mut wrapper (required for source mode)
          --filter <Ns.Or.Type>     restrict mutation to this type / namespace prefix
          --test-class <FQN>        restrict the tests run to this class (default: all)
          --host <xunit|mtp>        warm-host flavour (default: auto-detect) —
                                    xunit = in-process xUnit v3 host, mtp = framework-
                                    agnostic Microsoft.Testing.Platform host (xUnit v3,
                                    TUnit, ...). Auto picks xunit for xUnit v3 targets,
                                    mtp for everything else
          --workers <N>             parallel warm workers (default: CPUs-1)
          --numeric-literals        also mutate numeric literals (noisy; off by default)
          --json <file>             write a Stryker-schema mutation report
          --html <file>             write a self-contained HTML report

        e.g.  mutate --target bin/Polly.Core.dll --tests bin/Polly.Core.Tests.dll \
                     --filter Polly.Retry.RetryHelper --test-class Polly.Core.Tests.Retry.RetryHelperTests -w 4
        """);
    return target is null || tests is null ? 1 : 0;
}

target = Path.GetFullPath(target);
tests = Path.GetFullPath(tests);
if (!File.Exists(target)) { Console.Error.WriteLine($"target not found: {target}"); return 1; }
if (!File.Exists(tests)) { Console.Error.WriteLine($"tests not found: {tests}"); return 1; }
var testDir = Path.GetDirectoryName(tests)!;
var testClass = Arg("--test-class");
var filter = Arg("--filter");
int workers = int.TryParse(Arg("--workers") ?? Arg("-w"), out var wn) ? wn : Math.Max(1, Environment.ProcessorCount - 1);
var self = Assembly.GetEntryAssembly()!.Location;
void Say(string s) => Console.WriteLine(s);
var sw = Stopwatch.StartNew();

// 1. Instrument the target. Two front-ends:
//    (a) --source-project: build the target FROM SOURCE via the csc wrapper, doing a
//        type-aware Roslyn schemata rewrite (valid IL by construction, no IL weave).
//    (b) default: Cecil static IL rewrite of the pre-built target on disk.
IReadOnlyList<Mutant> catalog;
if (Arg("--source-project") is { } sourceProject)
{
    catalog = InstrumentFromSource(Path.GetFullPath(sourceProject), Arg("--tf") ?? "net8.0",
        Arg("--wrapper"), filter, target);
}
else
{
    Func<TypeDefinition, bool>? typeFilter = filter is null ? null : td =>
    {
        var fn = td.FullName;
        return fn == filter || fn.StartsWith(filter + ".") || fn.StartsWith(filter + "/");
    };
    var pristine = Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target) + ".orig.dll");
    var pristinePdb = Path.ChangeExtension(pristine, ".pdb");
    var targetPdb = Path.ChangeExtension(target, ".pdb");
    if (!File.Exists(pristine))
    {
        File.Copy(target, pristine, overwrite: true);
        if (File.Exists(targetPdb)) File.Copy(targetPdb, pristinePdb, overwrite: true);
    }
    // IL-verification backstop (on by default; --no-verify to skip): drop any mutant
    // whose woven IL is unverifiable so the engine never ships an InvalidProgram.
    Func<string, IReadOnlySet<string>>? verify = Flag("--no-verify") ? null : dll => IlVerify(dll, testDir);
    catalog = CecilInstrumenter.Instrument(pristine, target,
        new InstrumentOptions { TypeFilter = typeFilter, NumericLiterals = Flag("--numeric-literals"), Verify = verify });
}

// Make the runtime resolvable for the cold subprocess (deps.json + beside the dll).
File.Copy(Path.Combine(AppContext.BaseDirectory, "Mutator.Runtime.dll"),
    Path.Combine(testDir, "Mutator.Runtime.dll"), overwrite: true);
PatchDepsJson(Path.ChangeExtension(tests, ".deps.json"), Path.GetFileNameWithoutExtension(tests));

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
// when the target's tests installed an adapter (e.g. the GuardedTimeProvider). Turned into
// a per-mutant ceiling so a mutant that inflates an operation is killed at the report site
// (no hang, no respawn) instead of at the outer timeout.
var caseBudget = new Dictionary<string, double>();
if (File.Exists(covFile + ".budget"))
    foreach (var l in File.ReadLines(covFile + ".budget"))
    {
        var sp = l.Split('\t');
        if (sp.Length == 2 && double.TryParse(sp[1], out var v)) caseBudget[sp[0]] = v;
    }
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
// SOURCE-REWRITE front-end: build the target project through the csc wrapper, which
// does a type-aware Roslyn schemata rewrite and emits a mutant catalog. The produced
// assembly references the real Mutator.Runtime (shared ActiveId/Hit state), so the
// rest of the pipeline (coverage / warm / cold / report) is identical to the Cecil path.
IReadOnlyList<Mutant> InstrumentFromSource(string proj, string tf, string? wrapperArg, string? typeFilter, string outTarget)
{
    if (wrapperArg is null) { Console.Error.WriteLine("--source-project needs --wrapper <csc-mut path>"); Environment.Exit(1); }
    var wrapperExe = Directory.Exists(wrapperArg) ? Path.Combine(wrapperArg, "csc-mut") : wrapperArg;
    if (!File.Exists(wrapperExe)) { Console.Error.WriteLine($"csc-mut not found: {wrapperExe}"); Environment.Exit(1); }
    var (dotnet, cscDll) = FindCsc();
    var runtimeDll = Path.Combine(AppContext.BaseDirectory, "Mutator.Runtime.dll");
    var catFile = Path.GetTempFileName();

    Say($"  source-rewrite: building {Path.GetFileName(proj)} ({tf}) via csc-mut …");
    var bsw = Stopwatch.StartNew();
    var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var a in new[] { "build", proj, "-c", "Debug", "-f", tf,
        $"/p:CscToolPath={Path.GetDirectoryName(wrapperExe)}", "/p:CscToolExe=" + Path.GetFileName(wrapperExe),
        "/p:UseSharedCompilation=false", "--no-incremental" }) psi.ArgumentList.Add(a);
    psi.Environment["CSC_REAL_HOST"] = dotnet;
    psi.Environment["CSC_REAL_DLL"] = cscDll;
    psi.Environment["CSC_MUT_RUNTIME"] = runtimeDll;
    psi.Environment["CSC_MUT_CATALOG"] = catFile;
    if (typeFilter is not null) psi.Environment["CSC_MUT_FILTER"] = typeFilter;
    var bp = Process.Start(psi)!;
    var bout = bp.StandardOutput.ReadToEndAsync(); var berr = bp.StandardError.ReadToEndAsync();
    bp.WaitForExit();
    if (bp.ExitCode != 0)
    {
        Console.Error.WriteLine(bout.Result); Console.Error.WriteLine(berr.Result);
        Console.Error.WriteLine("source build failed"); Environment.Exit(1);
    }

    // Copy the freshly-built instrumented assembly over the test dir's copy.
    var built = GetProp(dotnet, proj, tf, "TargetPath");
    File.Copy(built, outTarget, overwrite: true);
    var builtPdb = Path.ChangeExtension(built, ".pdb");
    if (File.Exists(builtPdb)) File.Copy(builtPdb, Path.ChangeExtension(outTarget, ".pdb"), overwrite: true);
    Say($"  instrumented in {bsw.Elapsed.TotalSeconds:F1}s -> {Path.GetFileName(outTarget)}");

    var raw = JsonSerializer.Deserialize<List<WrapMutant>>(File.ReadAllText(catFile))!;
    return raw.Select(w => new Mutant
    {
        Id = w.Id, DeclaringType = w.DeclaringType, MethodName = w.MethodName,
        Operator = w.Category, Symbol = w.Symbol,
        Source = new SourceInfo(w.File, w.StartLine, w.StartColumn, w.EndLine, w.EndColumn, w.LineText)
    }).ToList();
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
        var csc = Directory.GetDirectories(sdks).OrderBy(d => d)
            .Select(d => Path.Combine(d, "Roslyn", "bincore", "csc.dll")).LastOrDefault(File.Exists);
        var dn = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        if (csc is not null && File.Exists(dn)) return (dn, csc);
    }
    throw new InvalidOperationException("could not locate real csc.dll under the .NET SDK");
}

static string GetProp(string dotnet, string proj, string tf, string name)
{
    var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, UseShellExecute = false };
    foreach (var a in new[] { "msbuild", proj, $"-getProperty:{name}", $"-p:TargetFramework={tf}", "-p:Configuration=Debug", "-nologo" })
        psi.ArgumentList.Add(a);
    var p = Process.Start(psi)!; var outp = p.StandardOutput.ReadToEnd().Trim(); p.WaitForExit();
    return outp;
}

// ---------------------------------------------------------------------------
// Register Mutator.Runtime in the test app's deps.json so the framework-dependent
// host (the cold subprocess) adds it to the trusted-platform set. Idempotent.
static void PatchDepsJson(string depsPath, string testAsmName)
{
    if (!File.Exists(depsPath)) return;
    var root = JsonNode.Parse(File.ReadAllText(depsPath))!.AsObject();
    var lib = new JsonObject { ["runtime"] = new JsonObject { ["Mutator.Runtime.dll"] = new JsonObject() } };
    foreach (var target in root["targets"]!.AsObject())
    {
        var tobj = target.Value!.AsObject();
        tobj["Mutator.Runtime/1.0.0"] = lib.DeepClone();
        foreach (var entry in tobj)
            if (entry.Key.StartsWith(testAsmName + "/"))
            {
                var e = entry.Value!.AsObject();
                var deps = e["dependencies"]?.AsObject() ?? (JsonObject)(e["dependencies"] = new JsonObject())!;
                deps["Mutator.Runtime"] = "1.0.0";
            }
    }
    root["libraries"]!.AsObject()["Mutator.Runtime/1.0.0"] = new JsonObject { ["type"] = "reference", ["serviceable"] = false, ["sha512"] = "" };
    File.WriteAllText(depsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
}

// Run `ilverify` on the woven assembly and return the set of methods
// (TypeFullName::MethodName) with unverifiable IL. Degrades to empty (skip) if
// ilverify isn't installed. `InitOnly` on a .cctor is ignored — that's ilverify
// being stricter than the JIT (readonly-static assignment in a static ctor is legal).
static IReadOnlySet<string> IlVerify(string dll, string refDir)
{
    var bad = new HashSet<string>();
    var tool = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools", "ilverify");
    if (!File.Exists(tool)) tool = "ilverify";
    var fw = Directory.Exists("/usr/local/share/dotnet/shared/Microsoft.NETCore.App")
        ? Directory.GetDirectories("/usr/local/share/dotnet/shared/Microsoft.NETCore.App").OrderBy(x => x).LastOrDefault()
        : null;
    try
    {
        var psi = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(dll);
        // The woven assembly references Mutator.Runtime (Hit/GuardStack/ActiveId);
        // provide it (from our own dir) so those calls resolve during verification.
        var rt = Path.Combine(AppContext.BaseDirectory, "Mutator.Runtime.dll");
        if (File.Exists(rt)) { psi.ArgumentList.Add("-r"); psi.ArgumentList.Add(rt); }
        foreach (var r in Directory.GetFiles(refDir, "*.dll"))
            if (!string.Equals(r, dll, StringComparison.OrdinalIgnoreCase)) { psi.ArgumentList.Add("-r"); psi.ArgumentList.Add(r); }
        if (fw is not null)
            foreach (var r in Directory.GetFiles(fw, "*.dll")) { psi.ArgumentList.Add("-r"); psi.ArgumentList.Add(r); }
        using var p = Process.Start(psi)!;
        var outText = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(120000);
        foreach (Match mt in Regex.Matches(outText, @"Error \[(?<code>\w+)\]:.*? : (?<m>[^\[\]]+?)\]\[offset"))
        {
            if (mt.Groups["code"].Value == "InitOnly") continue;   // JIT-accepted; ilverify over-strict
            var name = mt.Groups["m"].Value;
            int paren = name.IndexOf('(');
            bad.Add((paren >= 0 ? name[..paren] : name).Trim());
        }
    }
    catch { /* ilverify unavailable -> no backstop, don't fail the run */ }
    return bad;
}

record WrapMutant(int Id, string DeclaringType, string MethodName, string Category, string Symbol,
    string File, int StartLine, int StartColumn, int EndLine, int EndColumn, string LineText);
