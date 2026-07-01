using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using Microsoft.Testing.Platform.Extensions;
using Microsoft.Testing.Platform.Extensions.Messages;
using Mutator;
using Xunit.MicrosoftTestingPlatform;

// Each worker runs tests single-threaded so the WORKER PROCESSES parallelise
// (otherwise 8 workers × 12 intra-process threads oversubscribe the CPU).
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

// ============================================================================
// Mutation warm-pool host for a REAL Polly xunit.v3/MTP test project.
// Lives inside the test project as its custom entry point.
//   Orchestrator (default): scan + Harmony-patch list, one coverage pass,
//     shard covered mutants across N warm worker processes, parallel, respawn.
//   Worker (--worker): warm xunit.v3/MTP host looping on stdin COVER/RUN.
//
// Target assembly resolved from MUT_TARGET env (default Polly.Core via a
// known public type). Coverage attributed via xUnit.v3 TestContext.Current.
// ============================================================================

static Assembly TargetAssembly()
{
    var name = Environment.GetEnvironmentVariable("MUT_TARGET") ?? "Polly.Core";
    // Force-load by walking loaded assemblies / loading by simple name from base dir.
    var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name);
    if (loaded is not null) return loaded;
    var path = Path.Combine(AppContext.BaseDirectory, name + ".dll");
    return Assembly.LoadFrom(path);
}

// Make Debug.Assert failures THROW (caught as a test failure → mutant killed)
// instead of FailFast-ing the whole worker. Polly.Core (built Debug) is full of
// Debug.Assert; mutations that trip them would otherwise crash + force an
// expensive worker restart (cold re-discovery), wrecking throughput.
System.Diagnostics.Trace.Listeners.Clear();
System.Diagnostics.Trace.Listeners.Add(new ThrowingTraceListener());

var target = TargetAssembly();
// Mutate everything in the target assembly (scanner skips compiler-generated).
Func<Type, bool> scope = _ => true;

// xUnit.v3 ambient test context -> coverage attribution (no before-test hook).
MutantContext.CurrentTestResolver = () => Xunit.TestContext.Current?.Test?.TestDisplayName;

// ---------------------------------------------------------------------------
// WORKER
// ---------------------------------------------------------------------------
if (args.Length >= 1 && args[0] == "--worker")
{
    var ipc = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
    var mutants = MutationScanner.Scan(target, scope);
    MutantRegistry.Load(mutants);
    var harmony = new Harmony("polly.mut.worker");
    var transpiler = new HarmonyMethod(typeof(SchemataTranspiler), nameof(SchemataTranspiler.Transpiler));
    int patched = 0;
    foreach (var method in MutantRegistry.Methods)
        try { harmony.Patch(method, transpiler: transpiler); patched++; } catch { }

    async Task<MutCollector> RunTests(IReadOnlyCollection<string>? filterUids, bool recording)
    {
        var collector = new MutCollector();
        var a = new List<string> { "--no-progress", "--no-banner" };
        if (filterUids is { Count: > 0 }) { a.Add("--filter-uid"); a.AddRange(filterUids); }
        MutantContext.Recording = recording;
        if (recording) MutantContext.ClearCoverage();
        await TestPlatformTestFramework.RunAsync(a.ToArray(), (builder, _) => builder.TestHost.AddDataConsumer(_ => collector));
        MutantContext.Recording = false;
        return collector;
    }

    ipc.WriteLine($"READY {mutants.Count} {patched}");
    string? line;
    while ((line = Console.In.ReadLine()) is not null)
    {
        var parts = line.Split(' ', 3);
        if (parts[0] == "COVER")
        {
            MutantContext.ActiveId = 0;
            var col = await RunTests(null, recording: true);
            var cov = MutantContext.Coverage;
            using var w = new StreamWriter(parts[1]);
            foreach (var (mid, names) in cov)
            {
                var uids = names.SelectMany(n => col.UidByDisplay.TryGetValue(n, out var s) ? s.Keys : Enumerable.Empty<string>()).Distinct();
                w.WriteLine($"{mid}\t{string.Join("\t", uids)}");
            }
            ipc.WriteLine($"COVERED {cov.Count} {col.Passed} {col.Failed}");
        }
        else if (parts[0] == "RUN")
        {
            int id = int.Parse(parts[1]);
            var uids = parts.Length > 2 && parts[2].Length > 0 ? parts[2].Split('\t') : Array.Empty<string>();
            MutantContext.ActiveId = id;
            var col = await RunTests(uids, recording: false);
            ipc.WriteLine($"RES {id} {col.Passed} {col.Failed}");
        }
        else if (parts[0] == "BYE") break;
    }
    return;
}

// ---------------------------------------------------------------------------
// ORCHESTRATOR
// ---------------------------------------------------------------------------
int workerCount = args.Length >= 1 && int.TryParse(args[0], out var n) ? n : Math.Max(1, Environment.ProcessorCount - 1);
var self = System.Reflection.Assembly.GetEntryAssembly()!.Location;
void Log(string s) => Console.Error.WriteLine(s);

var swScan = Stopwatch.StartNew();
var catalog = MutationScanner.Scan(target, scope);
SourceMapper.TryBuild(target.Location)?.Enrich(catalog);
swScan.Stop();
var byId = catalog.ToDictionary(m => m.Id);
Log($"=== Polly mutation ({target.GetName().Name}): {catalog.Count} mutants, {workerCount} workers (scan {swScan.ElapsedMilliseconds} ms) ===");

ProcessStartInfo WorkerPsi()
{
    var psi = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    psi.ArgumentList.Add("exec"); psi.ArgumentList.Add(self); psi.ArgumentList.Add("--worker");
    psi.Environment["TESTINGPLATFORM_TELEMETRY_OPTOUT"] = "1";
    psi.Environment["MUT_TARGET"] = target.GetName().Name!;
    return psi;
}
async Task<string?> ReadUntil(Process p, string prefix, int timeoutMs)
{
    while (true)
    {
        var readTask = p.StandardOutput.ReadLineAsync();
        if (await Task.WhenAny(readTask, Task.Delay(timeoutMs)) != readTask) return null;
        var l = await readTask;
        if (l is null) return null;
        if (l.StartsWith(prefix)) return l;
    }
}

// Phase 1: coverage (one warm worker).
var swCover = Stopwatch.StartNew();
var coverProc = Process.Start(WorkerPsi())!;
_ = Task.Run(async () => { while (await coverProc.StandardError.ReadLineAsync() is not null) { } });
if (await ReadUntil(coverProc, "READY", 120000) is null) { Log("worker failed to start"); return; }
var covFile = Path.GetTempFileName();
await coverProc.StandardInput.WriteLineAsync($"COVER {covFile}");
await coverProc.StandardInput.FlushAsync();
var coveredLine = await ReadUntil(coverProc, "COVERED", 600000);
swCover.Stop();
var covMap = new Dictionary<int, string[]>();
foreach (var l in File.ReadLines(covFile))
{
    var sp = l.Split('\t');
    covMap[int.Parse(sp[0])] = sp.Skip(1).Where(x => x.Length > 0).ToArray();
}
try { await coverProc.StandardInput.WriteLineAsync("BYE"); coverProc.WaitForExit(3000); } catch { }
int basePass = 0, baseFail = 0;
if (coveredLine is not null) { var cs = coveredLine.Split(' '); basePass = int.Parse(cs[2]); baseFail = int.Parse(cs[3]); }
Log($"Coverage: {covMap.Count} covered mutants, baseline {basePass}p/{baseFail}f ({swCover.ElapsedMilliseconds} ms)");
if (baseFail != 0) Log("  !! baseline not green — schemata may have broken a method");

var covered = new List<Mutant>();
foreach (var m in catalog)
{
    if (covMap.TryGetValue(m.Id, out var uids) && uids.Length > 0) { m.CoveringTests = uids.Length; covered.Add(m); }
    else m.Status = MutantStatus.NoCoverage;
}

// Live dashboard (Stryker's own viewer over SSE).
var dash = new LiveDashboard(8500, () => ReportSchema.BuildReport(catalog, coveredBy: covMap), target.GetName().Name + " (live)");
try { dash.Start(); Log($"Live dashboard (Stryker UI): {dash.Url}"); } catch (Exception ex) { Log($"dashboard off: {ex.Message}"); }

// Phase 2: parallel warm workers.
var queue = new ConcurrentQueue<Mutant>(covered);
long perMutantMillisSum = 0;
int crashKilled = 0, done = 0;

async Task DriveWorker(int wid)
{
    while (!queue.IsEmpty)
    {
        var p = Process.Start(WorkerPsi())!;
        // Drain stderr so the worker never blocks on a full pipe buffer.
        var errBuf = new System.Text.StringBuilder();
        _ = Task.Run(async () => { string? e; while ((e = await p.StandardError.ReadLineAsync()) is not null) lock (errBuf) errBuf.AppendLine(e); });
        if (await ReadUntil(p, "READY", 120000) is null) { try { p.Kill(true); } catch { } continue; }
        while (queue.TryDequeue(out var m))
        {
            var uids = covMap[m.Id];
            var sw = Stopwatch.StartNew();
            await p.StandardInput.WriteLineAsync($"RUN {m.Id} {string.Join("\t", uids)}");
            await p.StandardInput.FlushAsync();
            var res = await ReadUntil(p, $"RES {m.Id} ", 60000);
            sw.Stop();
            if (res is null)
            {
                m.Status = MutantStatus.Killed; Interlocked.Increment(ref crashKilled);
                dash.MutantTested(m, covMap);
                if (crashKilled <= 2) { string e; lock (errBuf) e = errBuf.ToString(); Log($"  [crash #{m.Id}] {string.Join(" | ", e.Split('\n').Where(x => x.Length > 0).TakeLast(3))}"); }
                try { p.Kill(true); } catch { }
                break;
            }
            Interlocked.Add(ref perMutantMillisSum, sw.ElapsedMilliseconds);
            int failed = int.Parse(res.Split(' ')[3]);
            m.Status = failed > 0 ? MutantStatus.Killed : MutantStatus.Survived;
            dash.MutantTested(m, covMap);
            int d = Interlocked.Increment(ref done);
            if (d % 50 == 0) Log($"  ...{d}/{covered.Count}");
        }
        try { if (!p.HasExited) { await p.StandardInput.WriteLineAsync("BYE"); p.WaitForExit(3000); } } catch { }
    }
}

var swRun = Stopwatch.StartNew();
await Task.WhenAll(Enumerable.Range(0, workerCount).Select(DriveWorker));
swRun.Stop();
dash.Finished();

// Optional: upload the full report to the hosted Stryker Dashboard.
var apiKey = Environment.GetEnvironmentVariable("STRYKER_DASHBOARD_API_KEY");
if (!string.IsNullOrEmpty(apiKey))
{
    var json = ReportSchema.BuildReport(catalog, coveredBy: covMap);
    var proj = Environment.GetEnvironmentVariable("DASHBOARD_PROJECT") ?? $"github.com/local/{target.GetName().Name}";
    var ver = Environment.GetEnvironmentVariable("DASHBOARD_VERSION") ?? "main";
    Log("Dashboard upload: " + await DashboardClient.UploadAsync(json, proj, ver, apiKey));
}

int killed = catalog.Count(m => m.Status is MutantStatus.Killed or MutantStatus.Timeout);
int survived = catalog.Count(m => m.Status == MutantStatus.Survived);
int nocov = catalog.Count(m => m.Status == MutantStatus.NoCoverage);
int denom = killed + survived;
double totalSec = (swScan.ElapsedMilliseconds + swCover.ElapsedMilliseconds + swRun.ElapsedMilliseconds) / 1000.0;
Log("\n=== report ===");
Log($"  mutants: {catalog.Count}  killed: {killed} (crash {crashKilled})  survived: {survived}  no-coverage: {nocov}");
Log($"  mutation score (covered): {(denom == 0 ? 0 : 100.0 * killed / denom):F1}%");
Log($"  scan: {swScan.ElapsedMilliseconds} ms | coverage: {swCover.ElapsedMilliseconds} ms | mutants(wall,{workerCount}w): {swRun.ElapsedMilliseconds} ms");
Log($"  TOTAL: {totalSec:F1} s");
Log($"  avg per-mutant (warm,filtered): {(covered.Count == 0 ? 0 : (double)perMutantMillisSum / covered.Count):F0} ms | parallel speedup: {(swRun.ElapsedMilliseconds == 0 ? 0 : (double)perMutantMillisSum / swRun.ElapsedMilliseconds):F1}x");
Log($"  avg covering tests/mutant: {(covered.Count == 0 ? 0 : covered.Average(m => m.CoveringTests)):F1}");
try { File.WriteAllText("/tmp/polly-full-report.html", MutantPresenter.RenderHtml(catalog, $"{target.GetName().Name} mutation report")); } catch { }
if (Environment.GetEnvironmentVariable("DASH_HOLD") == "1") { Log($"Holding dashboard at {dash.Url} — Ctrl+C to exit."); await Task.Delay(Timeout.Infinite); }


internal sealed class ThrowingTraceListener : System.Diagnostics.TraceListener
{
    public override void Fail(string? message) => throw new InvalidOperationException("Debug.Assert: " + message);
    public override void Fail(string? message, string? detail) => throw new InvalidOperationException("Debug.Assert: " + message + " " + detail);
    public override void Write(string? message) { }
    public override void WriteLine(string? message) { }
}

internal sealed class MutCollector : IDataConsumer
{
    public int Passed, Failed;
    public readonly ConcurrentDictionary<string, ConcurrentDictionary<string, bool>> UidByDisplay = new();
    public string Uid => nameof(MutCollector);
    public string Version => "1.0.0";
    public string DisplayName => "c";
    public string Description => "";
    public Task<bool> IsEnabledAsync() => Task.FromResult(true);
    public Type[] DataTypesConsumed => new[] { typeof(TestNodeUpdateMessage) };
    public Task ConsumeAsync(IDataProducer p, IData value, CancellationToken ct)
    {
        var node = ((TestNodeUpdateMessage)value).TestNode;
        var s = node.Properties.SingleOrDefault<TestNodeStateProperty>();
        if (s is PassedTestNodeStateProperty) Passed++;
        else if (s is FailedTestNodeStateProperty or ErrorTestNodeStateProperty or TimeoutTestNodeStateProperty) Failed++;
        if (s is PassedTestNodeStateProperty or FailedTestNodeStateProperty)
            UidByDisplay.GetOrAdd(node.DisplayName, _ => new())[node.Uid.Value] = true;
        return Task.CompletedTask;
    }
}
