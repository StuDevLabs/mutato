// E29 extension — END-TO-END mutation run on real Polly.Core through the DIRECT
// TUnit host: instrument via csc-mut, coverage pass, then flip every mutant and run
// only its covering tests by invoking the source-generated delegates. ONE process,
// ONE worker — compare per-mutant cost against the MTP-host `mutate` run.
//
//   dotnet run experiments/E29_TUnitDirect/direct_mutate.cs
#:property PublishAot=false
#:project ../../src/Mutator.Runtime/Mutator.Runtime.csproj
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Mutator;

var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
// Resolve repo root robustly: walk up until we find the marker solution file.
var probe = new DirectoryInfo(Environment.CurrentDirectory);
while (probe is not null && !File.Exists(Path.Combine(probe.FullName, "MutationPrototype.slnx"))) probe = probe.Parent;
root = probe?.FullName ?? root;

var polly = Path.Combine(root, ".external/Polly");
var proj = Path.Combine(polly, "src/Polly.Core/Polly.Core.csproj");
var testDll = Path.Combine(polly, "artifacts/bin/Polly.Core.TUnitTests/debug/Polly.Core.TUnitTests.dll");
var testDir = Path.GetDirectoryName(testDll)!;
var wrapperDir = Path.Combine(root, "src/Mutator.Cli/bin/Debug/net10.0");
var catFile = Path.Combine(Path.GetTempPath(), "e29-mutants.json");

// A mutated Debug.Assert would FailFast the host; make it throw instead.
Trace.Listeners.Clear();
Trace.Listeners.Add(new ThrowingListener());

// ---- 1. Instrument Polly.Core through csc-mut (same build the CLI drives) ----
var dotnet = "/usr/local/share/dotnet/dotnet";
var cscDll = Directory.GetDirectories("/usr/local/share/dotnet/sdk")
    .OrderBy(d => Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : new Version(0, 0))
    .Select(d => Path.Combine(d, "Roslyn", "bincore", "csc.dll")).Last(File.Exists);
var sw = Stopwatch.StartNew();
var psi = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true };
foreach (var a in new[] { "build", proj, "-c", "Debug", "-f", "net8.0",
    $"/p:CscToolPath={wrapperDir}", "/p:CscToolExe=csc-mut", "/p:UseSharedCompilation=false", "--no-incremental" })
    psi.ArgumentList.Add(a);
psi.Environment["CSC_REAL_HOST"] = dotnet;
psi.Environment["CSC_REAL_DLL"] = cscDll;
psi.Environment["CSC_MUT_RUNTIME"] = typeof(MutantContext).Assembly.Location;
psi.Environment["CSC_MUT_CATALOG"] = catFile;
psi.Environment["CSC_MUT_ONLY"] = "Polly.Core.dll";
var bp = Process.Start(psi)!;
var so = bp.StandardOutput.ReadToEndAsync(); var se = bp.StandardError.ReadToEndAsync();
bp.WaitForExit();
if (bp.ExitCode != 0) { Console.Error.WriteLine(so.Result); Console.Error.WriteLine(se.Result); return 1; }
var built = Path.Combine(polly, "artifacts/bin/Polly.Core/debug_net8.0/Polly.Core.dll");
File.Copy(built, Path.Combine(testDir, "Polly.Core.dll"), overwrite: true);
Console.WriteLine($"instrumented Polly.Core in {sw.Elapsed.TotalSeconds:F1}s");

var catalog = JsonSerializer.Deserialize<List<CatMutant>>(File.ReadAllText(catFile))!;
if (Environment.GetEnvironmentVariable("E29_FILTER") is { Length: > 0 } flt)
    catalog = catalog.Where(m => m.DeclaringType == flt || m.DeclaringType.StartsWith(flt + ".")).ToList();
Console.WriteLine($"catalog: {catalog.Count} mutants");

// ---- 2. Load tests + discover runnables (once) -------------------------------
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    var name = new AssemblyName(e.Name).Name!;
    if (name == "Mutator.Runtime") return typeof(MutantContext).Assembly;   // shared statics
    var p = Path.Combine(testDir, name + ".dll");
    return File.Exists(p) ? Assembly.LoadFrom(p) : null;
};
sw.Restart();
var testAsm = Assembly.LoadFrom(testDll);
RuntimeHelpers.RunModuleConstructor(testAsm.ManifestModule.ModuleHandle);
var core = AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == "TUnit.Core");
var entries = (System.Collections.IDictionary)core.GetType("TUnit.Core.Sources")!.GetField("TestEntries")!.GetValue(null)!;
var iface = core.GetType("TUnit.Core.ITestEntrySource")!;

var runnables = new List<(string Id, Func<object> New, Func<object, CancellationToken, Task> Invoke)>();
foreach (System.Collections.DictionaryEntry kv in entries)
{
    var src = kv.Value!;
    if (!iface.IsInstanceOfType(src)) continue;
    var cls = (Type)iface.GetProperty("ClassType")!.GetValue(src)!;
    iface.GetMethod("GetFilterData")!.Invoke(src, [0]);
    var arr = (Array)src.GetType().GetField("_entries", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(src)!;
    foreach (var entry in arr)
    {
        var et = entry!.GetType();
        var name = (string)et.GetProperty("MethodName")!.GetValue(entry)!;
        int mi = (int)et.GetProperty("MethodIndex")!.GetValue(entry)!;
        var create = (Delegate)et.GetProperty("CreateInstance")!.GetValue(entry)!;
        var invoke = (Delegate)et.GetProperty("InvokeBody")!.GetValue(entry)!;
        var ds = (Array)et.GetProperty("TestDataSources")!.GetValue(entry)!;
        var rows = new List<object?[]>();
        if (ds.Length == 0) rows.Add([]);
        else foreach (var d in ds)
            if (d!.GetType().Name == "ArgumentsAttribute" && d.GetType().GetProperty("Values")?.GetValue(d) is object?[] v)
                rows.Add(v);
        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            runnables.Add(($"{cls.FullName}.{name}#{r}",
                () => create.DynamicInvoke((object)Type.EmptyTypes, (object)Array.Empty<object?>())!,
                async (inst, ct) => await (dynamic)invoke.DynamicInvoke(inst, mi, row, ct)!));
        }
    }
}
Console.WriteLine($"discovered {runnables.Count} runnable cases in {sw.ElapsedMilliseconds} ms");

async Task<bool> RunOne((string Id, Func<object> New, Func<object, CancellationToken, Task> Invoke) t, CancellationToken ct)
{
    // true = passed
    var inst = t.New();
    await t.Invoke(inst, ct);
    if (inst is IAsyncDisposable ad) await ad.DisposeAsync();
    else if (inst is IDisposable d) d.Dispose();
    return true;
}

// ---- 3. Coverage pass (baseline) ---------------------------------------------
sw.Restart();
MutantContext.ActiveId = 0;
MutantContext.HostActive = true;
MutantContext.ClearCoverage();
MutantContext.Recording = true;
var caseMs = new Dictionary<string, double>();
int basePassed = 0, baseFailed = 0;
foreach (var t in runnables)
{
    MutantContext.CurrentTest.Value = t.Id;
    var tsw = Stopwatch.StartNew();
    try { await RunOne(t, CancellationToken.None); basePassed++; }
    catch { baseFailed++; }
    caseMs[t.Id] = tsw.Elapsed.TotalMilliseconds;
}
MutantContext.Recording = false;
MutantContext.CurrentTest.Value = null;
var coverage = MutantContext.Coverage;   // mutantId -> test ids
var budgets = MutantContext.BudgetBaseline();
Console.WriteLine($"baseline: {basePassed} passed, {baseFailed} failed in {sw.Elapsed.TotalSeconds:F1}s " +
    $"({coverage.Count} mutants covered, {budgets.Count} tests reported budget magnitudes)");
if (baseFailed > 0) Console.WriteLine("  ! baseline not green — verdicts unreliable");

var byId = runnables.ToDictionary(t => t.Id);

// ---- 4. Mutant loop: flip -> run covering tests -------------------------------
sw.Restart();
int killed = 0, survived = 0, nocov = 0, timeouts = 0, coldSkipped = 0;
long testMs = 0;
foreach (var m in catalog)
{
    if (m.MethodName == ".cctor") { coldSkipped++; continue; }   // needs a fresh process
    if (!coverage.TryGetValue(m.Id, out var covering) || covering.Count == 0) { nocov++; continue; }

    var budget = TimeSpan.FromMilliseconds(Math.Clamp(4 * covering.Sum(u => caseMs.GetValueOrDefault(u)), 1500, 6000));
    double maxMag = covering.Select(u => budgets.GetValueOrDefault(u)).DefaultIfEmpty(0).Max();
    MutantContext.BudgetCeiling = maxMag <= 0 ? 0 : Math.Max(50, 8 * maxMag);
    MutantContext.ActiveId = m.Id;
    MutantContext.ArmDeadline((int)budget.TotalMilliseconds);
    var msw = Stopwatch.StartNew();
    bool fail = false, hung = false;
    using var cts = new CancellationTokenSource(budget);
    foreach (var uid in covering)
    {
        if (!byId.TryGetValue(uid, out var t)) continue;
        try
        {
            var run = RunOne(t, cts.Token);
            var done = await Task.WhenAny(run, Task.Delay(budget, CancellationToken.None));
            if (done != run) { hung = true; break; }    // abandon the stuck task (leaks; spike)
            await run;
        }
        catch { fail = true; break; }
    }
    msw.Stop();
    Interlocked.Add(ref testMs, msw.ElapsedMilliseconds);
    MutantContext.DisarmDeadline();
    MutantContext.BudgetCeiling = 0;
    MutantContext.ActiveId = 0;
    if (hung) { timeouts++; killed++; }
    else if (fail) killed++;
    else survived++;
}
sw.Stop();

int scored = killed + survived;
Console.WriteLine($"""

    direct-host mutation run (1 process, sequential):
      mutants   : {catalog.Count}   killed {killed} (incl. {timeouts} timeout)   survived {survived}   no-coverage {nocov}   cold-skipped {coldSkipped}
      score     : {(scored == 0 ? 0 : 100.0 * killed / scored):F1}% (covered)
      wall      : {sw.Elapsed.TotalSeconds:F1}s for the mutant loop,  ~{(scored > 0 ? (double)sw.ElapsedMilliseconds / scored : 0):F1} ms/mutant
    """);
return 0;

record CatMutant(int Id, string DeclaringType, string MethodName, string Category, string Symbol);

sealed class ThrowingListener : TraceListener
{
    public override void Fail(string? message, string? detailMessage) =>
        throw new InvalidOperationException($"Debug.Assert failed: {message} {detailMessage}");
    public override void Write(string? message) { }
    public override void WriteLine(string? message) { }
}
