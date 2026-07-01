using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Testing.Platform.Builder;
using Microsoft.Testing.Platform.Extensions;
using Microsoft.Testing.Platform.Extensions.Messages;
using Mono.Cecil;
using Mutator;
using TUnit.Core;

// ============================================================================
// E16 — E11's warm worker pool, but the mutants are injected by a Cecil STATIC
// REWRITE instead of a Harmony runtime detour.
//
//   Orchestrator: instrument SampleLib.dll ON DISK once (schemata baked in by
//                 SchemataWriter), then run the same flow as E11 — one coverage
//                 pass -> mutant->covering-uids map, shard covered mutants across
//                 N warm workers, drive in parallel, respawn on crash.
//   Worker:       a WARM MTP/TUnit host that loads the instrumented SampleLib by
//                 normal binding (no Harmony, no patching). Loop on stdin:
//                 COVER (record coverage) / RUN (set ActiveId, run covering tests).
//
// The only mechanism change from E11 is WHERE the mutants come from; the warm
// host, coverage filtering, sharding and flip-a-static-field model are identical.
// ============================================================================

// ---------------------------------------------------------------------------
// WORKER  (no scan, no Harmony — the on-disk assembly is already instrumented)
// ---------------------------------------------------------------------------
if (args.Length >= 1 && args[0] == "--worker")
{
    var ipc = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };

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
            MutantContext.ActiveId = 0;
            var col = await RunTests(null, recording: true);
            var cov = MutantContext.Coverage;   // mutantId (baked into the IL) -> display names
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
var outputDir = Path.GetDirectoryName(self)!;
void Log(string s) => Console.Error.WriteLine(s);

// ---- Instrument SampleLib.dll on disk (the static rewrite) ----------------
var sampleLib = Path.Combine(outputDir, "SampleLib.dll");
var pristine = Path.Combine(outputDir, "SampleLib.orig.dll");
var catalog = InstrumentInPlace(sampleLib, pristine);
var byId = catalog.ToDictionary(m => m.Id);
Log($"=== E16 Cecil warm pool: instrumented SampleLib.dll, {catalog.Count} mutants, {workerCount} workers ===");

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
        var readTask = p.StandardOutput.ReadLineAsync();
        var done = await Task.WhenAny(readTask, Task.Delay(timeoutMs));
        if (done != readTask) return null;
        var l = await readTask;
        if (l is null) return null;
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
if (baselineFail != 0)
    Log($"  ! WARNING: baseline NOT green ({baselineFail} failed) — the static rewrite changed behaviour!");
else
    Log("  baseline GREEN — instrumentation is behaviour-preserving with no active mutant.");

// Mark no-coverage; queue the rest.
var covered = new List<Mutant>();
foreach (var m in catalog)
{
    if (covMap.TryGetValue(m.Id, out var uids) && uids.Length > 0) { m.CoveringTests = uids.Length; covered.Add(m); }
    else m.Status = MutantStatus.NoCoverage;
}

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
                m.Status = MutantStatus.Killed; Interlocked.Increment(ref crashKilled);
                try { p.Kill(true); } catch { }
                break;
            }
            Interlocked.Add(ref perMutantMillisSum, sw.ElapsedMilliseconds);
            int failed = int.Parse(res.Split(' ')[3]);
            m.Status = failed > 0 ? MutantStatus.Killed : MutantStatus.Survived;
        }
        try { if (!p.HasExited) { await p.StandardInput.WriteLineAsync("BYE"); p.WaitForExit(2000); } } catch { }
    }
}

var swRun = Stopwatch.StartNew();
await Task.WhenAll(Enumerable.Range(0, workerCount).Select(DriveWorker));
swRun.Stop();

// ---- Report ----------------------------------------------------------------
int killed = catalog.Count(m => m.Status is MutantStatus.Killed or MutantStatus.Timeout);
int survived = catalog.Count(m => m.Status == MutantStatus.Survived);
int nocov = catalog.Count(m => m.Status == MutantStatus.NoCoverage);
int denom = killed + survived;
Log("\n=== report (Cecil static rewrite, via warm MTP/TUnit pool) ===");
Log($"  mutants: {catalog.Count}  killed: {killed} (crash-killed {crashKilled})  survived: {survived}  no-coverage: {nocov}");
Log($"  mutation score (covered): {(denom == 0 ? 0 : 100.0 * killed / denom):F1}%");
Log($"  coverage phase: {swCover.ElapsedMilliseconds} ms; mutant phase (wall, {workerCount} workers): {swRun.ElapsedMilliseconds} ms");
Log($"  avg per-mutant (warm, coverage-filtered): {(covered.Count == 0 ? 0 : (double)perMutantMillisSum / covered.Count):F0} ms");

var survivors = catalog.Where(m => m.Status == MutantStatus.Survived).ToList();
if (survivors.Count > 0)
{
    Log("\n  covered survivors (the real test gaps this run found):");
    foreach (var m in survivors) Log($"    #{m.Id} {m.Location}  {m.Operator} [{m.Symbol}]");
}

var noCovMethods = catalog.Where(m => m.Status == MutantStatus.NoCoverage)
    .GroupBy(m => m.MethodName).OrderByDescending(g => g.Count())
    .Select(g => $"{g.Key}({g.Count()})");
Log($"\n  no-coverage methods (untested code surfaced): {string.Join(", ", noCovMethods)}");

// ---- Emit the standard reports off the engine (validates source + report wiring)
int sourceResolved = catalog.Count(m => m.Source is not null);
var jsonPath = Path.Combine(Path.GetTempPath(), "e16_report.json");
var htmlPath = Path.Combine(Path.GetTempPath(), "e16_report.html");
File.WriteAllText(jsonPath, ReportSchema.BuildReport(catalog, coveredBy: covMap));
File.WriteAllText(htmlPath, MutantPresenter.RenderHtml(catalog.ToList(), "SampleLib (Cecil engine)"));
Log($"\n  source-mapped: {sourceResolved}/{catalog.Count} mutants (PDB)");
Log($"  Stryker-schema JSON: {jsonPath}");
Log($"  HTML report:         {htmlPath}");

return;

// ===========================================================================
// instrumentation
// ===========================================================================

// Instrument SampleLib.dll in place via the engine. Idempotent across re-runs:
// keeps a pristine copy (+ its PDB, for source mapping) and always instruments
// FROM it, so a re-run without a rebuild doesn't double-weave.
static IReadOnlyList<Mutant> InstrumentInPlace(string dllPath, string pristineDll)
{
    var dllPdb = Path.ChangeExtension(dllPath, ".pdb");
    var pristinePdb = Path.ChangeExtension(pristineDll, ".pdb");

    bool alreadyWoven;
    using (var probe = ModuleDefinition.ReadModule(dllPath, new ReaderParameters { InMemory = true }))
        alreadyWoven = probe.AssemblyReferences.Any(a => a.Name == "Mutator.Runtime");

    if (!alreadyWoven) // fresh build output = pristine; stash it (with symbols)
    {
        File.Copy(dllPath, pristineDll, overwrite: true);
        if (File.Exists(dllPdb)) File.Copy(dllPdb, pristinePdb, overwrite: true);
    }

    return CecilInstrumenter.Instrument(pristineDll, dllPath,
        new InstrumentOptions { TypeFilter = td => td.Namespace == "SampleLib" });
}

// ===========================================================================
// support types
// ===========================================================================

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
