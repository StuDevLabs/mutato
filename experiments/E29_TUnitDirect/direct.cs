// E29 — direct TUnit host spike (no MTP).
//   Discover ONCE from TUnit.Core's source-generated registry (Sources.TestEntries →
//   ITestEntrySource.Materialize → TestMetadata), then execute tests by invoking the
//   generated delegates (InstanceFactory + TestInvoker) directly. Measures the per-run
//   cost the MTP pipeline adds (builder + DI + discovery per RUN) vs a raw warm loop.
//
//   dotnet run experiments/E29_TUnitDirect/direct.cs -- sample/SampleLib.Tests/bin/Debug/net10.0/SampleLib.Tests.dll
// File-based apps default PublishAot=true, which flips IsDynamicCodeSupported=false in
// the runtimeconfig even under `dotnet run` — breaking NSubstitute/Castle proxies in
// the hosted tests. Force it off:
#:property PublishAot=false
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

var testDll = Path.GetFullPath(args[0]);
var dir = Path.GetDirectoryName(testDll)!;
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    var p = Path.Combine(dir, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(p) ? Assembly.LoadFrom(p) : null;
};

// ---- 1. Discovery (once) ---------------------------------------------------
var sw = Stopwatch.StartNew();
var testAsm = Assembly.LoadFrom(testDll);
// The TUnit source generator registers everything from a module initializer.
RuntimeHelpers.RunModuleConstructor(testAsm.ManifestModule.ModuleHandle);

var core = Assembly.Load(new AssemblyName("TUnit.Core"));
var sourcesType = core.GetType("TUnit.Core.Sources")!;
var entries = (System.Collections.IDictionary)sourcesType.GetField("TestEntries")!.GetValue(null)!;
Console.WriteLine($"TestEntries: {entries.Count} entry-source group(s)");

// Drive the source-generated TestEntry<T> objects directly: each carries
// CreateInstance (Func<Type[],object[],T>), InvokeBody (Func<T,int,object[],
// CancellationToken,ValueTask> — a real cancellation token!) and its MethodIndex.
var entrySourceIface = core.GetType("TUnit.Core.ITestEntrySource")!;

// A "runnable" = one (entry, argument-row). [Arguments] rows are expanded here;
// other IDataSourceAttribute kinds would need TUnit's TestBuilder (spike limitation).
var runnables = new List<(string Id, string Name, Func<object> NewInstance, Func<object, CancellationToken, Task> Invoke)>();
int unsupported = 0;

foreach (System.Collections.DictionaryEntry kv in entries)
{
    var src = kv.Value!;
    if (!entrySourceIface.IsInstanceOfType(src)) continue;
    var cls = (Type)entrySourceIface.GetProperty("ClassType")!.GetValue(src)!;
    // Force materialization, then read the private entries array.
    entrySourceIface.GetMethod("GetFilterData")!.Invoke(src, [0]);
    var entryArr = (Array)src.GetType().GetField("_entries", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(src)!;
    foreach (var entry in entryArr)
    {
        var et = entry!.GetType();
        var name = (string)et.GetProperty("MethodName")!.GetValue(entry)!;
        int methodIndex = (int)et.GetProperty("MethodIndex")!.GetValue(entry)!;
        var createInstance = (Delegate)et.GetProperty("CreateInstance")!.GetValue(entry)!;
        var invokeBody = (Delegate)et.GetProperty("InvokeBody")!.GetValue(entry)!;
        var dataSources = (Array)et.GetProperty("TestDataSources")!.GetValue(entry)!;

        var rows = new List<object?[]>();
        if (dataSources.Length == 0) rows.Add([]);
        else
            foreach (var ds in dataSources)
            {
                // ArgumentsAttribute carries its values directly; anything else
                // needs the engine's data pipeline — count + skip honestly.
                var vp = ds!.GetType().GetProperty("Values");
                if (ds.GetType().Name == "ArgumentsAttribute" && vp?.GetValue(ds) is object?[] vals)
                    rows.Add(vals);
                else unsupported++;
            }

        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            var id = $"{cls.FullName}.{name}#{r}";
            runnables.Add((id, name,
                () => createInstance.DynamicInvoke((object)Type.EmptyTypes, (object)Array.Empty<object?>())!,
                async (inst, ct) => await (dynamic)invokeBody.DynamicInvoke(inst, methodIndex, row, ct)!));
        }
    }
}
sw.Stop();
Console.WriteLine($"discovered {runnables.Count} runnable test cases in {sw.ElapsedMilliseconds} ms (once)"
    + (unsupported > 0 ? $" — {unsupported} non-[Arguments] data sources skipped" : ""));

// ---- 2. Warm execution loop ------------------------------------------------
async Task<(int passed, int failed)> RunAll(Func<(string Id, string Name, Func<object> NewInstance, Func<object, CancellationToken, Task> Invoke), bool>? filter = null, bool verbose = false)
{
    int passed = 0, failed = 0;
    foreach (var t in runnables)
    {
        if (filter is not null && !filter(t)) continue;
        try
        {
            var inst = t.NewInstance();
            await t.Invoke(inst, CancellationToken.None);
            passed++;
            if (inst is IAsyncDisposable ad) await ad.DisposeAsync();
            else if (inst is IDisposable d) d.Dispose();
        }
        catch (Exception ex)
        {
            failed++;
            if (verbose)
            {
                var e = ex is TargetInvocationException tie ? tie.InnerException! : ex;
                Console.WriteLine($"   FAIL {t.Id}: {e.Message.Split('\n')[0]}");
                if (failed == 1) Console.WriteLine(e.StackTrace);
            }
        }
    }
    return (passed, failed);
}

sw.Restart();
var (p1, f1) = await RunAll(verbose: Environment.GetEnvironmentVariable("E29_VERBOSE") == "1");
sw.Stop();
Console.WriteLine($"run #1 (cold JIT): {p1} passed, {f1} failed in {sw.Elapsed.TotalMilliseconds:F0} ms");

// Timed warm full-suite runs — the number to beat is MTP's per-RUN pipeline cost
// (~50ms+ builder/DI/discovery even when 1 test is selected). Iterations adapt to
// suite size so big sequential suites don't take minutes.
int N = sw.ElapsedMilliseconds > 2000 ? 3 : 50;
sw.Restart();
for (int i = 0; i < N; i++) await RunAll();
sw.Stop();
Console.WriteLine($"warm full-suite: {sw.Elapsed.TotalMilliseconds / N:F2} ms/run ({runnables.Count} tests, {N} runs)");

// Filtered "covering tests" run — the actual per-mutant shape (subset of tests).
var one = runnables[0].Id;
sw.Restart();
for (int i = 0; i < 200; i++) await RunAll(t => t.Id == one);
sw.Stop();
Console.WriteLine($"warm single-test [{one}]: {sw.Elapsed.TotalMilliseconds / 200:F3} ms/run");

// ---- 3. Failure + cancellation proof (SampleLib-specific; skipped elsewhere) ---
if (!runnables.Any(t => t.Name == "IsPositive_checks_sign")) return;
// A failing assertion must throw (= mutant KILLED). We fake a "mutant" by running
// IsPositive(0, expected: false) — row #2 — which passes, then corrupting nothing
// but instead running a row that asserts the WRONG expectation via a fresh entry
// invoke: IsPositive row #0 is (1, true); invoking the SumTo test body against a
// broken assumption isn't possible without a mutant, so instead we verify that a
// genuinely-failing row (constructed by swapping the expected flag) throws.
var pos = runnables.First(t => t.Name == "IsPositive_checks_sign" && t.Id.EndsWith("#0"));
var i2 = pos.NewInstance();
try { await pos.Invoke(i2, CancellationToken.None); Console.WriteLine("control (correct row): PASS as expected"); }
catch (Exception ex) { Console.WriteLine($"control (correct row): unexpected failure! {ex.GetType().Name}: {ex.Message.Split('\n')[0]}"); }

// wrong row: IsPositive(0) with expected=true — the assertion must throw.
var (wbEntry, wbIndex, wbCreate) = FindEntry("IsPositive_checks_sign");
try
{
    var inst = wbCreate.DynamicInvoke((object)Type.EmptyTypes, (object)Array.Empty<object?>())!;
    await (dynamic)wbEntry.DynamicInvoke(inst, wbIndex, new object?[] { 0, true }, CancellationToken.None)!;
    Console.WriteLine("wrong row: DID NOT THROW — failure detection broken!");
}
catch (Exception ex)
{
    Console.WriteLine($"wrong row: threw {ex.GetType().Name} — failure detection works (mutant would be KILLED)");
}

(Delegate invokeBody, int methodIndex, Delegate createInstance) FindEntry(string methodName)
{
    foreach (System.Collections.DictionaryEntry kv in entries)
    {
        var src = kv.Value!;
        if (!entrySourceIface.IsInstanceOfType(src)) continue;
        entrySourceIface.GetMethod("GetFilterData")!.Invoke(src, [0]);
        var arr = (Array)src.GetType().GetField("_entries", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(src)!;
        foreach (var entry in arr)
        {
            var et = entry!.GetType();
            if ((string)et.GetProperty("MethodName")!.GetValue(entry)! != methodName) continue;
            return ((Delegate)et.GetProperty("InvokeBody")!.GetValue(entry)!,
                    (int)et.GetProperty("MethodIndex")!.GetValue(entry)!,
                    (Delegate)et.GetProperty("CreateInstance")!.GetValue(entry)!);
        }
    }
    throw new InvalidOperationException(methodName);
}
