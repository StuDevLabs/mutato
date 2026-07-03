using System.Diagnostics;
using System.Reflection;
using Mutator;
using Xunit.Runners;

// ============================================================================
// E10 — Our Harmony mutation engine vs REAL Polly.Core + its REAL xUnit tests,
// scoped to Polly.Retry.RetryHelper.
//
// LESSON from the first run: some mutants crash the whole process uncatchably
// (overflow -> FailFast, StackOverflow, etc.), not just infinite loops. The
// in-process model can't recover from those. So this version uses PROCESS
// ISOLATION: an orchestrator scans + classifies, and each mutant is tested in
// a short-lived WORKER child process. A worker that crashes or times out =>
// the mutant is KILLED (the bad behaviour was detected) and we carry on.
// The Harmony engine still does all the work in-process inside each worker.
// ============================================================================

var testDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
    "..", "..", "..", "..", "..", ".external", "Polly",
    "artifacts", "bin", "Polly.Core.Tests", "debug_net8.0"));
var pollyCorePath = Path.Combine(testDir, "Polly.Core.dll");
var testDll = Path.Combine(testDir, "Polly.Core.Tests.dll");
const string TestClass = "Polly.Core.Tests.Retry.RetryHelperTests";

// Resolve Polly.Core + test deps from Polly's output dir; pin Polly.Core once.
var loaded = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    var name = new AssemblyName(e.Name).Name!;
    if (loaded.TryGetValue(name, out var a)) return a;
    var p = Path.Combine(testDir, name + ".dll");
    if (File.Exists(p)) { var asm = Assembly.LoadFrom(p); loaded[name] = asm; return asm; }
    return null;
};
var pollyCore = Assembly.LoadFrom(pollyCorePath);
loaded["Polly.Core"] = pollyCore;

Func<Type, bool> scopeToRetryHelper = t => t.FullName == "Polly.Retry.RetryHelper";

// ---------------------------------------------------------------------------
// WORKER MODE: apply mutant N, run the test class, print one RESULT line.
// ---------------------------------------------------------------------------
if (args.Length >= 2 && args[0] == "--worker")
{
    int activeId = int.Parse(args[1]);
    var mutants = MutationScanner.Scan(pollyCore, scopeToRetryHelper);
    MutantRegistry.Load(mutants);
    var harmony = new HarmonyLib.Harmony("e10.worker");
    var transpiler = new HarmonyLib.HarmonyMethod(typeof(SchemataTranspiler), nameof(SchemataTranspiler.Transpiler));
    foreach (var method in MutantRegistry.Methods)
        try { harmony.Patch(method, transpiler: transpiler); } catch { }

    MutantContext.ActiveId = activeId;
    int passed = 0, failed = 0;
    using var done = new ManualResetEventSlim(false);
    using var runner = AssemblyRunner.WithoutAppDomain(testDll);
    runner.OnTestPassed = _ => Interlocked.Increment(ref passed);
    runner.OnTestFailed = _ => Interlocked.Increment(ref failed);
    runner.OnExecutionComplete = _ => done.Set();
    var opts = AssemblyRunnerStartOptions.Empty;
    opts.TypesToRun = new[] { TestClass };
    opts.Parallel = false;
    runner.Start(opts);
    done.Wait();
    Console.Out.Flush();
    Console.WriteLine($"RESULT passed={passed} failed={failed}");
    Console.Out.Flush();
    return;
}

// ---------------------------------------------------------------------------
// ORCHESTRATOR MODE
// ---------------------------------------------------------------------------
void Say(string s) => Console.WriteLine(s);
var self = Assembly.GetEntryAssembly()!.Location;

// Discover the mutant catalog once (in-process scan, no patching here).
var catalog = MutationScanner.Scan(pollyCore, scopeToRetryHelper);
int resolved = SourceMapper.TryBuild(pollyCore.Location)?.Enrich(catalog) ?? 0;
Say($"=== E10: Polly.Retry.RetryHelper — {catalog.Count} mutants ({resolved} mapped to source, process-isolated workers) ===");

// Run one worker child; returns (crashed, passed, failed).
(bool crashed, int passed, int failed) RunWorker(int id, int timeoutMs = 30000)
{
    var psi = new ProcessStartInfo("dotnet")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    psi.ArgumentList.Add("exec");
    psi.ArgumentList.Add(self);
    psi.ArgumentList.Add("--worker");
    psi.ArgumentList.Add(id.ToString());

    using var p = Process.Start(psi)!;
    string outText = p.StandardOutput.ReadToEnd();
    p.StandardError.ReadToEnd();
    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return (true, 0, 0); }
    var line = outText.Split('\n').FirstOrDefault(l => l.StartsWith("RESULT"));
    if (line is null || p.ExitCode != 0) return (true, 0, 0);   // crash/failfast => killed
    var parts = line.Split(' ');
    int passed = int.Parse(parts[1].Split('=')[1]);
    int failed = int.Parse(parts[2].Split('=')[1].Trim());
    return (false, passed, failed);
}

// Baseline (mutant 0) sanity.
var swAll = Stopwatch.StartNew();
var baseSw = Stopwatch.StartNew();
var bl = RunWorker(0);
baseSw.Stop();
Say($"Baseline (id=0): passed={bl.passed} failed={bl.failed} crashed={bl.crashed}  ({baseSw.ElapsedMilliseconds} ms)");

int killed = 0, survived = 0, crashedKilled = 0;
foreach (var m in catalog)
{
    var r = RunWorker(m.Id);
    string status;
    if (r.crashed) { m.Status = MutantStatus.Killed; killed++; crashedKilled++; status = "KILLED*  (process crash/timeout)"; }
    else if (r.failed > 0) { m.Status = MutantStatus.Killed; killed++; status = $"KILLED   (failed {r.failed})"; }
    else { m.Status = MutantStatus.Survived; survived++; status = "SURVIVED"; }
    Say($"  [{m.Id,2}] {status,-32} {m.Location,-28} {m.Operator}: {m.Symbol}");
}
swAll.Stop();

// Survivors as code — the actionable output (test gaps).
var survivors = catalog.Where(m => m.Status == MutantStatus.Survived).ToList();
if (survivors.Count > 0)
{
    Say($"\n=== {survivors.Count} SURVIVING mutants (as code — these are the test gaps) ===");
    Say(MutantPresenter.RenderReport(survivors));
}

var htmlPath = "/tmp/polly-mutation-report.html";
File.WriteAllText(htmlPath, MutantPresenter.RenderHtml(catalog, "Polly.Core RetryHelper — mutation report"));
Say($"HTML report: {htmlPath}");

int denom = killed + survived;
Say("\n=== report ===");
Say($"  mutants    : {catalog.Count}");
Say($"  killed     : {killed}   (of which {crashedKilled} via process crash/timeout isolation)");
Say($"  survived   : {survived}");
Say($"  mutation score = {(denom == 0 ? 0 : 100.0 * killed / denom):F1}%");
Say($"  wall time  : {swAll.Elapsed.TotalSeconds:F1}s for {catalog.Count} isolated workers " +
    $"(~{(catalog.Count == 0 ? 0 : swAll.ElapsedMilliseconds / catalog.Count)} ms/mutant incl. process start)");
