using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using Microsoft.Testing.Platform.Builder;
using Microsoft.Testing.Platform.Extensions;
using Microsoft.Testing.Platform.Extensions.Messages;
using Mutator;
using SampleLib;
using TUnit.Core;

// ============================================================================
// E11 — Warm worker pool + coverage filtering + parallelism, all on MTP/TUnit.
//
//   Orchestrator: scan + one coverage pass -> mutant->covering-test-uids map.
//                 Shard covered mutants across N long-lived worker processes,
//                 drive them in parallel, respawn on crash.
//   Worker:       a WARM MTP/TUnit host. On startup: scan + Harmony-patch once,
//                 then loop on stdin: COVER (record per-test coverage) / RUN
//                 (set ActiveId, run ONLY the covering tests). Process stays
//                 alive across many mutants -> amortizes startup/JIT/load.
//
// MTP hijacks Console.Out, so worker IPC uses a direct stdout fd + line prefixes.
// ============================================================================

Func<Type, bool> scope = t => t.Namespace == "SampleLib";

// ---------------------------------------------------------------------------
// WORKER
// ---------------------------------------------------------------------------
if (args.Length >= 1 && args[0] == "--worker")
{
    // Direct stdout fd for IPC (unaffected by MTP's Console.Out hijacking).
    var ipc = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };

    var mutants = MutationScanner.Scan(typeof(Maths).Assembly, scope);
    MutantRegistry.Load(mutants);
    var harmony = new Harmony("e11.worker");
    var transpiler = new HarmonyMethod(typeof(SchemataTranspiler), nameof(SchemataTranspiler.Transpiler));
    foreach (var method in MutantRegistry.Methods)
        try { harmony.Patch(method, transpiler: transpiler); } catch { }

    async Task<Collector> RunTests(IReadOnlyCollection<string>? filterUids, bool recording)
    {
        var collector = new Collector();
        var a = new List<string> { "--no-progress", "--no-banner" };
        if (filterUids is { Count: > 0 }) { a.Add("--filter-uid"); a.AddRange(filterUids); }
        var arr = a.ToArray();
        MutantContext.Recording = recording;
        if (recording) MutantContext.ClearCoverage();
        ITestApplicationBuilder builder = await TestApplication.CreateBuilderAsync(arr);
        TUnit.Engine.Framework.TestingPlatformBuilderHook.AddExtensions(builder, arr);
        builder.TestHost.AddDataConsumer(_ => collector);
        using ITestApplication app = await builder.BuildAsync();
        await app.RunAsync();
        MutantContext.Recording = false;
        return collector;
    }

    ipc.WriteLine("READY");
    string? line;
    while ((line = Console.In.ReadLine()) is not null)
    {
        var parts = line.Split(' ', 3);
        if (parts[0] == "COVER")
        {
            // parts[1] = output file path
            MutantContext.ActiveId = 0;
            var col = await RunTests(null, recording: true);
            var cov = MutantContext.Coverage;   // mutantId -> display names
            using var w = new StreamWriter(parts[1]);
            foreach (var (mid, names) in cov)
            {
                var uids = names.SelectMany(n => col.UidByDisplay.TryGetValue(n, out var s) ? s.Keys : Enumerable.Empty<string>()).Distinct();
                // TAB-delimited: TUnit uids contain commas and spaces (param type lists).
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

var catalog = MutationScanner.Scan(typeof(Maths).Assembly, scope);
SourceMapper.TryBuild(typeof(Maths).Assembly.Location)?.Enrich(catalog);
var byId = catalog.ToDictionary(m => m.Id);
Log($"=== E11 warm pool: {catalog.Count} mutants, {workerCount} workers ===");

ProcessStartInfo WorkerPsi()
{
    var psi = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    psi.ArgumentList.Add("exec"); psi.ArgumentList.Add(self); psi.ArgumentList.Add("--worker");
    psi.Environment["TESTINGPLATFORM_TELEMETRY_OPTOUT"] = "1";
    return psi;
}
// Read worker stdout until a line with the given prefix (skipping MTP noise). Null if process died.
async Task<string?> ReadUntil(Process p, string prefix, int timeoutMs)
{
    while (true)
    {
        var readTask = p.StandardOutput.ReadLineAsync();
        var done = await Task.WhenAny(readTask, Task.Delay(timeoutMs));
        if (done != readTask) return null;            // timeout
        var l = await readTask;
        if (l is null) return null;                   // process exited
        if (l.StartsWith(prefix)) return l;
    }
}

// ---- Phase 1: coverage (one warm worker) ----------------------------------
var swCover = Stopwatch.StartNew();
var coverProc = Process.Start(WorkerPsi())!;
await ReadUntil(coverProc, "READY", 60000);
var covFile = Path.GetTempFileName();
await coverProc.StandardInput.WriteLineAsync($"COVER {covFile}");
await coverProc.StandardInput.FlushAsync();
var coveredLine = await ReadUntil(coverProc, "COVERED", 120000);
swCover.Stop();

var covMap = new Dictionary<int, string[]>();
foreach (var l in File.ReadLines(covFile))
{
    var sp = l.Split('\t');
    covMap[int.Parse(sp[0])] = sp.Skip(1).Where(x => x.Length > 0).ToArray();
}
await coverProc.StandardInput.WriteLineAsync("BYE"); coverProc.WaitForExit(2000);
int baselinePass = 0, baselineFail = 0;
if (coveredLine is not null) { var cs = coveredLine.Split(' '); baselinePass = int.Parse(cs[2]); baselineFail = int.Parse(cs[3]); }
Log($"Coverage: {covMap.Count} covered mutants, baseline {baselinePass}p/{baselineFail}f ({swCover.ElapsedMilliseconds} ms)");

// Mark no-coverage mutants; queue the rest.
var covered = new List<Mutant>();
foreach (var m in catalog)
{
    if (covMap.TryGetValue(m.Id, out var uids) && uids.Length > 0) { m.CoveringTests = uids.Length; covered.Add(m); }
    else m.Status = MutantStatus.NoCoverage;
}

// ---- Live dashboard (Stryker's own viewer over SSE) -----------------------
var dash = new LiveDashboard(8500, () => ReportSchema.BuildReport(catalog, coveredBy: covMap), "SampleLib (live)");
dash.Start();
Log($"Live dashboard (Stryker UI): {dash.Url}");
bool demo = Environment.GetEnvironmentVariable("DASH_DEMO") == "1";

// ---- Phase 2: shard covered mutants across N warm workers (parallel) -------
var queue = new ConcurrentQueue<Mutant>(covered);
long perMutantMillisSum = 0;
int crashKilled = 0;

async Task DriveWorker(int wid)
{
    while (!queue.IsEmpty)
    {
        var p = Process.Start(WorkerPsi())!;
        if (await ReadUntil(p, "READY", 60000) is null) { try { p.Kill(true); } catch { } continue; }
        while (queue.TryDequeue(out var m))
        {
            var uids = covMap[m.Id];
            var sw = Stopwatch.StartNew();
            await p.StandardInput.WriteLineAsync($"RUN {m.Id} {string.Join("\t", uids)}");
            await p.StandardInput.FlushAsync();
            var res = await ReadUntil(p, $"RES {m.Id} ", 30000);
            sw.Stop();
            if (res is null)
            {
                // worker crashed/timed out on this mutant -> killed, respawn.
                m.Status = MutantStatus.Killed; Interlocked.Increment(ref crashKilled);
                dash.MutantTested(m, covMap);
                try { p.Kill(true); } catch { }
                break;
            }
            Interlocked.Add(ref perMutantMillisSum, sw.ElapsedMilliseconds);
            var rp = res.Split(' ');
            int failed = int.Parse(rp[3]);
            m.Status = failed > 0 ? MutantStatus.Killed : MutantStatus.Survived;
            dash.MutantTested(m, covMap);
            if (demo) await Task.Delay(120);   // slow down so live updates are watchable
        }
        try { if (!p.HasExited) { await p.StandardInput.WriteLineAsync("BYE"); p.WaitForExit(2000); } } catch { }
    }
}

var swRun = Stopwatch.StartNew();
await Task.WhenAll(Enumerable.Range(0, workerCount).Select(DriveWorker));
swRun.Stop();
dash.Finished();
Log($"Dashboard live at {dash.Url} — open it in a browser.");

// ---- Report ----------------------------------------------------------------
int killed = catalog.Count(m => m.Status is MutantStatus.Killed or MutantStatus.Timeout);
int survived = catalog.Count(m => m.Status == MutantStatus.Survived);
int nocov = catalog.Count(m => m.Status == MutantStatus.NoCoverage);
int denom = killed + survived;
Log("\n=== report ===");
Log($"  mutants: {catalog.Count}  killed: {killed} (crash-killed {crashKilled})  survived: {survived}  no-coverage: {nocov}");
Log($"  mutation score (covered): {(denom == 0 ? 0 : 100.0 * killed / denom):F1}%");
Log($"  coverage phase: {swCover.ElapsedMilliseconds} ms");
Log($"  mutant phase (wall, {workerCount} workers): {swRun.ElapsedMilliseconds} ms");
Log($"  sum of per-mutant test time: {perMutantMillisSum} ms over {covered.Count} covered");
Log($"  => avg per-mutant (warm, coverage-filtered): {(covered.Count == 0 ? 0 : (double)perMutantMillisSum / covered.Count):F0} ms");
Log($"  => parallel speedup: {(swRun.ElapsedMilliseconds == 0 ? 0 : (double)perMutantMillisSum / swRun.ElapsedMilliseconds):F1}x");
Log($"  avg covering tests/mutant: {(covered.Count == 0 ? 0 : covered.Average(m => m.CoveringTests)):F1}");

if (Environment.GetEnvironmentVariable("DASH_HOLD") == "1")
{
    Log($"Holding dashboard at {dash.Url} (DASH_HOLD=1) — Ctrl+C to exit.");
    await Task.Delay(Timeout.Infinite);
}


// TUnit hook: attribute coverage to the current test (flows via AsyncLocal).
public sealed class CoverageHook
{
    [BeforeEvery(HookType.Test)]
    public static void Before(TestContext ctx)
    {
        MutantContext.CurrentTest.Value = ctx.Metadata.DisplayName;
        ctx.AddAsyncLocalValues();
    }
}

internal sealed class Collector : IDataConsumer
{
    public int Passed, Failed;
    public readonly ConcurrentDictionary<string, ConcurrentDictionary<string, bool>> UidByDisplay = new();
    public string Uid => nameof(Collector);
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
