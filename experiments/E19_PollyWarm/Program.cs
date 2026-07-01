using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using E19;
using Mono.Cecil;
using Mutator;

// ============================================================================
// E19 — the HYBRID warm/cold runner for the Polly path, on the Cecil engine.
//
//   * Warm bulk: one long-lived process hosts xUnit v3 in-process (discover
//     once, flip MutantContext.ActiveId per mutant). ~5x faster than a fresh
//     process per mutant. Hardened in-proc: a throwing TraceListener turns a
//     mutated Debug.Assert into a kill (not a FailFast), and the engine's
//     recursion guard turns runaway recursion into a catchable kill.
//   * Cold tail: mutants a warm process structurally can't handle — those in a
//     static ctor (.cctor, cached at first type load) — are run each in a fresh
//     subprocess (MUTANT_ACTIVE_ID env), so the .cctor re-runs mutated.
//   * Respawn backstop: if the warm worker dies unexpectedly (a hard crash we
//     didn't harden against), the orchestrator knows the active mutant, marks it
//     killed, respawns the worker, and continues.
//
// The xUnit v3 DLLs are Private=false and resolved from Polly's output at
// runtime, so the resolver is installed before any xUnit-referencing method JITs
// (all such code is in Worker(), reached only after the resolver is set).
// ============================================================================

var testDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
    "..", "..", "..", "..", "..", ".external", "Polly",
    "artifacts", "bin", "Polly.Core.Tests", "debug_net8.0"));
var pollyCorePath = Path.Combine(testDir, "Polly.Core.dll");
var pristinePath = Path.Combine(testDir, "Polly.Core.orig.dll");
var testDll = Path.Combine(testDir, "Polly.Core.Tests.dll");
const string TestClass = "Polly.Core.Tests.Retry.RetryHelperTests";

// ---- WORKER MODE -----------------------------------------------------------
if (args.Length >= 1 && args[0] == "--worker")
{
    // Install the resolver BEFORE Worker() JITs (it references xUnit types).
    AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
    {
        var name = new AssemblyName(e.Name).Name!;
        if (name == "Mutator.Runtime") return typeof(MutantContext).Assembly;
        var p = Path.Combine(testDir, name + ".dll");
        return File.Exists(p) ? Assembly.LoadFrom(p) : null;
    };
    await WarmWorker.Run(testDir, testDll, TestClass);
    return;
}

// ---- ORCHESTRATOR MODE -----------------------------------------------------
void Say(string s) => Console.WriteLine(s);
var self = Assembly.GetEntryAssembly()!.Location;

var catalog = Instrument();
// Make the runtime resolvable for the COLD subprocess (self-hosting test exe
// resolves via deps.json, not app-dir probing).
File.Copy(Path.Combine(AppContext.BaseDirectory, "Mutator.Runtime.dll"),
    Path.Combine(testDir, "Mutator.Runtime.dll"), overwrite: true);
PatchDepsJson(Path.Combine(testDir, "Polly.Core.Tests.deps.json"));

// Partition: a static-ctor mutant can't be flipped in a warm process (runs once
// at type load) -> cold. Everything else -> warm.
var cold = catalog.Where(m => m.MethodName == ".cctor").ToList();
var warm = catalog.Where(m => m.MethodName != ".cctor").ToList();
Say($"=== E19 hybrid: {catalog.Count} mutants ({catalog.Count(m => m.Source is not null)} mapped) " +
    $"— {warm.Count} warm, {cold.Count} cold(.cctor) ===");

ProcessStartInfo WorkerPsi()
{
    var psi = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    psi.ArgumentList.Add("exec"); psi.ArgumentList.Add(self); psi.ArgumentList.Add("--worker");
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

int workers = args.Length >= 1 && int.TryParse(args[0], out var wn) ? wn : Math.Max(1, Environment.ProcessorCount - 1);

// Spawn a warm worker; return it once it reports READY (discovery done). Null on failure.
async Task<Process?> SpawnWorker()
{
    var wp = Process.Start(WorkerPsi())!;
    _ = Task.Run(() => wp.StandardError.ReadToEnd());   // drain stderr so it can't block
    return await ReadUntil(wp, "READY", 90000) is null ? null : wp;
}

// ---- Coverage pass (one worker): baseline + which tests cover each mutant ----
var covProc = await SpawnWorker();
if (covProc is null) { Say("worker failed to start"); return; }
var covFile = Path.GetTempFileName();
await covProc.StandardInput.WriteLineAsync($"COVER {covFile}"); await covProc.StandardInput.FlushAsync();
var cov = (await ReadUntil(covProc, "COVERED ", 120000))?.Split(' ');
try { await covProc.StandardInput.WriteLineAsync("BYE"); covProc.WaitForExit(2000); } catch { }
if (cov is null) { Say("coverage pass crashed"); return; }
Say($"Baseline: passed={cov[2]} failed={cov[3]}  {(cov[3] == "0" ? "→ GREEN" : "→ NOT GREEN")}");

var covMap = new Dictionary<int, string[]>();
foreach (var l in File.ReadLines(covFile))
{
    var sp = l.Split('\t');
    covMap[int.Parse(sp[0])] = sp.Skip(1).Where(s => s.Length > 0).ToArray();
}

// Warm mutants with no covering test can't be killed by this suite -> NoCoverage.
var warmCovered = new List<Mutant>();
foreach (var m in warm)
    if (covMap.TryGetValue(m.Id, out var u) && u.Length > 0) { m.CoveringTests = u.Length; warmCovered.Add(m); }
    else m.Status = MutantStatus.NoCoverage;
double avgCov = warmCovered.Count == 0 ? 0 : warmCovered.Average(m => m.CoveringTests);
Say($"Coverage: {warmCovered.Count}/{warm.Count} warm mutants covered, avg {avgCov:F0} covering tests/mutant " +
    $"(of {cov[2]}p+{cov[3]}f total) → run only those per mutant");

// ---- Warm phase: shard COVERED warm mutants across N workers (dynamic queue) -
var queue = new ConcurrentQueue<Mutant>(warmCovered);
long warmMs = 0; int crashKilled = 0, respawns = 0;

async Task DriveWorker()
{
    var wp = await SpawnWorker();
    if (wp is null) return;
    while (queue.TryDequeue(out var m))
    {
        var sw = Stopwatch.StartNew();
        // run ONLY the covering test cases for this mutant
        await wp.StandardInput.WriteLineAsync($"RUN {m.Id}\t{string.Join("\t", covMap[m.Id])}");
        await wp.StandardInput.FlushAsync();
        var res = await ReadUntil(wp, $"RES {m.Id} ", 60000);
        sw.Stop();
        if (res is null)
        {
            // worker died on this (already-dequeued) mutant -> killed; respawn.
            m.Status = MutantStatus.Killed; Interlocked.Increment(ref crashKilled);
            try { wp.Kill(true); } catch { }
            wp = await SpawnWorker();
            if (wp is null) return;
            Interlocked.Increment(ref respawns);
            continue;
        }
        Interlocked.Add(ref warmMs, sw.ElapsedMilliseconds);
        m.Status = int.Parse(res.Split(' ')[3]) > 0 ? MutantStatus.Killed : MutantStatus.Survived;
    }
    try { await wp.StandardInput.WriteLineAsync("BYE"); wp.WaitForExit(2000); } catch { }
}

var swWarm = Stopwatch.StartNew();
await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => DriveWorker()));
swWarm.Stop();

// ---- Cold phase: .cctor mutants, fresh process each (also parallel) --------
var swCold = Stopwatch.StartNew();
var coldGate = new SemaphoreSlim(workers);
await Task.WhenAll(cold.Select(async m =>
{
    await coldGate.WaitAsync();
    try
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("exec"); psi.ArgumentList.Add(testDll);
        psi.ArgumentList.Add("-class"); psi.ArgumentList.Add(TestClass);
        psi.Environment["MUTANT_ACTIVE_ID"] = m.Id.ToString();
        using var cp = Process.Start(psi)!;
        var so = cp.StandardOutput.ReadToEndAsync(); var se = cp.StandardError.ReadToEndAsync();
        if (!cp.WaitForExit(90000)) { try { cp.Kill(true); } catch { } m.Status = MutantStatus.Killed; }
        else m.Status = cp.ExitCode != 0 ? MutantStatus.Killed : MutantStatus.Survived;
        await Task.WhenAll(so, se);
    }
    finally { coldGate.Release(); }
}));
swCold.Stop();

// ---- Report ----------------------------------------------------------------
int killed = catalog.Count(m => m.Status is MutantStatus.Killed);
int survived = catalog.Count(m => m.Status == MutantStatus.Survived);
int nocov = catalog.Count(m => m.Status == MutantStatus.NoCoverage);
int denom = killed + survived;
double speedup = swWarm.ElapsedMilliseconds > 0 ? (double)warmMs / swWarm.ElapsedMilliseconds : 0;
int ran = Math.Max(1, warmCovered.Count - crashKilled);
Say("\n=== report (hybrid: coverage-filtered parallel warm + cold .cctor + respawn) ===");
Say($"  mutants   : {catalog.Count}   killed: {killed}  (crash-killed via respawn: {crashKilled})   survived: {survived}   no-coverage: {nocov}");
Say($"  score     : {(denom == 0 ? 0 : 100.0 * killed / denom):F1}% (covered)");
Say($"  workers   : {workers}   ({respawns} respawn)");
Say($"  warm phase: {swWarm.Elapsed.TotalSeconds:F2}s wall for {warmCovered.Count} covered mutants " +
    $"(sum {warmMs}ms → {speedup:F1}x parallel, avg {warmMs / ran} ms/mutant, only covering tests)");
Say($"  cold phase: {swCold.Elapsed.TotalSeconds:F2}s for {cold.Count} .cctor mutant(s)");
Say($"  TOTAL     : {(swWarm.Elapsed + swCold.Elapsed).TotalSeconds:F2}s wall");
var survivors = catalog.Where(m => m.Status == MutantStatus.Survived).OrderBy(m => m.Id);
Say($"  survivors : {string.Join(", ", survivors.Select(m => $"#{m.Id} {m.Operator}@{m.Location}"))}");
return;

// ---------------------------------------------------------------------------
IReadOnlyList<Mutant> Instrument()
{
    var dllPdb = Path.ChangeExtension(pollyCorePath, ".pdb");
    var pristinePdb = Path.ChangeExtension(pristinePath, ".pdb");
    // Snapshot the pristine dll+pdb write-once. Instrument always reads from this
    // snapshot, so a partial (.dll-only) restore of Polly.Core.dll can't leave a
    // mismatched pdb behind. Delete Polly.Core.orig.* to re-snapshot after a rebuild.
    if (!File.Exists(pristinePath))
    {
        File.Copy(pollyCorePath, pristinePath, overwrite: true);
        if (File.Exists(dllPdb)) File.Copy(dllPdb, pristinePdb, overwrite: true);
    }
    return CecilInstrumenter.Instrument(pristinePath, pollyCorePath,
        new InstrumentOptions { TypeFilter = td => td.FullName == "Polly.Retry.RetryHelper" });
}

static void PatchDepsJson(string depsPath)
{
    var root = JsonNode.Parse(File.ReadAllText(depsPath))!.AsObject();
    var lib = new JsonObject { ["runtime"] = new JsonObject { ["Mutator.Runtime.dll"] = new JsonObject() } };
    foreach (var target in root["targets"]!.AsObject())
    {
        var tobj = target.Value!.AsObject();
        tobj["Mutator.Runtime/1.0.0"] = lib.DeepClone();
        foreach (var entry in tobj)
            if (entry.Key.StartsWith("Polly.Core.Tests/"))
            {
                var deps = entry.Value!.AsObject()["dependencies"]?.AsObject()
                    ?? (JsonObject)(entry.Value!.AsObject()["dependencies"] = new JsonObject());
                deps["Mutator.Runtime"] = "1.0.0";
            }
    }
    root["libraries"]!.AsObject()["Mutator.Runtime/1.0.0"] = new JsonObject { ["type"] = "reference", ["serviceable"] = false, ["sha512"] = "" };
    File.WriteAllText(depsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
}
