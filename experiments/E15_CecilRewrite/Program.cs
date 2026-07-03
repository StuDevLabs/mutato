using System.Reflection;
using System.Runtime.Loader;
using E15_CecilRewrite;
using Mono.Cecil;
using Mutator;

// E15 — Cecil static-rewrite spike (Option A).
//
// Proves the engine can drop Harmony's live-detour: weave the SAME schemata with
// Mono.Cecil into an assembly on disk, load it once, and flip mutants by writing
// MutantContext.ActiveId. Validates the two things Harmony hid from us — loop
// guards and exception-handler preservation — and diffs the Cecil operator scan
// against the existing Harmony scanner for parity.

var baseDir = AppContext.BaseDirectory;
string TargetDll(string name) => Path.Combine(baseDir, name);

Console.WriteLine("=== E15: Cecil static-rewrite spike ===\n");

// ---------------------------------------------------------------------------
// 1. Scan + weave E15Target.dll -> E15Target.Instrumented.dll
// ---------------------------------------------------------------------------
var input = TargetDll("E15_Target.dll");
var output = TargetDll("E15_Target.Instrumented.dll");

var mutants = WeaveAssembly(input, output, out var weavedMethods);
Console.WriteLine($"Scanned E15Target: {mutants.Count} mutants across {weavedMethods} methods.");
Console.WriteLine($"Wrote {Path.GetFileName(output)}.\n");

// ---------------------------------------------------------------------------
// 2. Load the instrumented copy in an isolated ALC that SHARES Mutator
//    (so MutantContext.ActiveId we write here is the one the IL reads).
// ---------------------------------------------------------------------------
var alc = new SharedRuntimeContext();
var asm = alc.LoadFromAssemblyPath(output);
var targets = asm.GetType("E15Target.Targets")!;

MethodInfo M(string n) => targets.GetMethod(n, BindingFlags.Public | BindingFlags.Static)!;
var byMethod = mutants.GroupBy(m => m.Method.Name).ToDictionary(g => g.Key, g => g.ToList());

// ---------------------------------------------------------------------------
// 3a. Plain arithmetic — original vs every mutant.
// ---------------------------------------------------------------------------
Demo("Compute(3, 4)  [expect 14]", M("Compute"), new object[] { 3, 4 }, byMethod["Compute"]);

// ---------------------------------------------------------------------------
// 3b. Branch + strings.
// ---------------------------------------------------------------------------
Demo("Classify(75)  [expect \"pass\"]", M("Classify"), new object[] { 75 }, byMethod["Classify"]);

// ---------------------------------------------------------------------------
// 3c. THE EXCEPTION-REGION TEST. SafeDivide(10, 0): the original divides by
//     zero and the catch returns -1. The div->mul mutant removes the throw
//     (10*0=0) AND the finally must still run. Proves handlers survived weaving.
// ---------------------------------------------------------------------------
Demo("SafeDivide(10, 2)  [expect 5]", M("SafeDivide"), new object[] { 10, 2 }, byMethod["SafeDivide"]);
Demo("SafeDivide(10, 0)  [original hits catch -> -1]", M("SafeDivide"), new object[] { 10, 0 }, byMethod["SafeDivide"]);

// ---------------------------------------------------------------------------
// 3d. THE LOOP-GUARD TEST. SumTo(5)=15. The `i++` (add) -> sub mutant makes the
//     loop never terminate; the injected guard must throw instead of hanging.
// ---------------------------------------------------------------------------
Demo("SumTo(5)  [expect 15]", M("SumTo"), new object[] { 5 }, byMethod["SumTo"]);

// ---------------------------------------------------------------------------
// 4. Operator parity: Cecil scanner vs the existing Harmony scanner.
// ---------------------------------------------------------------------------
Console.WriteLine("\n=== Operator parity: Cecil scan vs Harmony scan ===");
CompareScanners("E15Target", input, typeof(E15Target.Targets).Assembly);
CompareScanners("SampleLib", TargetDll("SampleLib.dll"), typeof(SampleLib.Maths).Assembly);

Console.WriteLine("\n=== done ===");
return;

// ===========================================================================
// helpers
// ===========================================================================

static List<CecilMutant> WeaveAssembly(string input, string output, out int methods)
{
    // InMemory so we don't lock the original on disk.
    using var module = ModuleDefinition.ReadModule(input, new ReaderParameters { InMemory = true });
    var mutants = CecilScanner.Scan(module);
    SchemataWriter.Weave(module, mutants);
    module.Write(output);
    methods = mutants.Select(m => m.Method).Distinct().Count();
    return mutants;
}

static void Demo(string title, MethodInfo method, object[] args, List<CecilMutant> mutants)
{
    Console.WriteLine($"--- {title}");
    MutantContext.ActiveId = 0;
    Console.WriteLine($"    original           => {Invoke(method, args)}");
    foreach (var m in mutants)
    {
        MutantContext.ActiveId = m.Id;
        var label = $"#{m.Id} {m.Operator} [{m.Symbol}]";
        Console.WriteLine($"    {label,-40} => {Invoke(method, args)}");
    }
    MutantContext.ActiveId = 0;
    Console.WriteLine();
}

static string Invoke(MethodInfo method, object[] args)
{
    try
    {
        var r = method.Invoke(null, args);
        return r?.ToString() ?? "null";
    }
    catch (TargetInvocationException tie) when (tie.InnerException is MutationLoopException)
    {
        return "KILLED by loop guard (would have hung)";
    }
    catch (TargetInvocationException tie)
    {
        return $"threw {tie.InnerException?.GetType().Name}: {tie.InnerException?.Message}";
    }
}

static void CompareScanners(string name, string dllPath, Assembly loaded)
{
    using var module = ModuleDefinition.ReadModule(dllPath, new ReaderParameters { InMemory = true });
    var cecil = CecilScanner.Scan(module);
    var harmony = MutationScanner.Scan(loaded);

    // Compare by (method, operator, symbol) multiset.
    static Dictionary<string, int> Key(IEnumerable<(string m, string op, string sym)> xs)
    {
        var d = new Dictionary<string, int>();
        foreach (var (m, op, sym) in xs)
        {
            var k = $"{m}::{op}::{sym}";
            d[k] = d.TryGetValue(k, out var c) ? c + 1 : 1;
        }
        return d;
    }

    var cKey = Key(cecil.Select(m => (m.Method.Name, m.Operator, m.Symbol)));
    var hKey = Key(harmony.Select(m => (m.Method.Name, m.Operator, m.Symbol)));

    var all = cKey.Keys.Union(hKey.Keys).OrderBy(k => k).ToList();
    int agree = 0, cOnly = 0, hOnly = 0;
    var diffs = new List<string>();
    foreach (var k in all)
    {
        cKey.TryGetValue(k, out var c);
        hKey.TryGetValue(k, out var h);
        if (c == h) { agree += c; }
        else
        {
            if (c > h) cOnly += c - h; else hOnly += h - c;
            diffs.Add($"      {k}  cecil={c} harmony={h}");
        }
    }

    Console.WriteLine($"\n  {name}: cecil={cecil.Count} harmony={harmony.Count}  " +
                      $"agreeing={agree} cecil-only={cOnly} harmony-only={hOnly}");
    if (diffs.Count > 0)
    {
        Console.WriteLine("    differences (expected: Harmony has LINQ + numeric-literal + boolean operators not ported in this spike):");
        foreach (var d in diffs) Console.WriteLine(d);
    }
    else
    {
        Console.WriteLine("    exact match.");
    }
}

/// <summary>Loads the instrumented assembly in isolation but lets Mutator (the
/// MutantContext runtime) and framework assemblies fall through to the default
/// context, so the active-mutant field is shared with this host.</summary>
file sealed class SharedRuntimeContext() : AssemblyLoadContext("instrumented", isCollectible: true)
{
    protected override Assembly? Load(AssemblyName name) => null; // defer all deps to Default
}
