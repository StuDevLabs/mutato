using System.Reflection;
using System.Runtime.Loader;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;
using E21_DnlibRewrite;
using Mutator;
using Cecil = Mono.Cecil;

// E21 — dnlib static-rewrite spike.
//
// Re-runs the E15 Cecil spike on dnlib instead, to weigh dnlib vs Mono.Cecil for
// the mutation engine. Proves the SAME four things E15 proved — schemata flip,
// exception-region survival, loop-guard, operator parity — but against dnlib, and
// adds the one capability the memory says Cecil forced us to give up:
// **the woven assembly keeps a VALID PDB** (Cecil path deletes it after weaving).

var baseDir = AppContext.BaseDirectory;
string Dll(string name) => Path.Combine(baseDir, name);

Console.WriteLine("=== E21: dnlib static-rewrite spike ===\n");

var input = Dll("E15_Target.dll");
var output = Dll("E15_Target.DnInstrumented.dll");

// ---------------------------------------------------------------------------
// 1. Scan + weave WITH symbols, and write a valid PDB alongside.
// ---------------------------------------------------------------------------
var mutants = WeaveAssembly(input, output, out var weavedMethods);
Console.WriteLine($"Scanned E15_Target: {mutants.Count} mutants across {weavedMethods} methods.");
Console.WriteLine($"Wrote {Path.GetFileName(output)} (+ .pdb: {File.Exists(Path.ChangeExtension(output, ".pdb"))}).\n");

// ---------------------------------------------------------------------------
// 2. Load the instrumented copy in a shared-runtime ALC and flip mutants.
// ---------------------------------------------------------------------------
var alc = new SharedRuntimeContext();
var asm = alc.LoadFromAssemblyPath(output);
var targets = asm.GetType("E15Target.Targets")!;
MethodInfo M(string n) => targets.GetMethod(n, BindingFlags.Public | BindingFlags.Static)!;
var byMethod = mutants.GroupBy(m => m.Method.Name.String).ToDictionary(g => g.Key, g => g.ToList());

Demo("Compute(3, 4)  [expect 14]", M("Compute"), new object[] { 3, 4 }, byMethod["Compute"]);
Demo("Classify(75)  [expect \"pass\"]", M("Classify"), new object[] { 75 }, byMethod["Classify"]);
// Exception-region survival: try/catch/finally must stay valid after the splice.
Demo("SafeDivide(10, 2)  [expect 5]", M("SafeDivide"), new object[] { 10, 2 }, byMethod["SafeDivide"]);
Demo("SafeDivide(10, 0)  [original hits catch -> -1]", M("SafeDivide"), new object[] { 10, 0 }, byMethod["SafeDivide"]);
// Loop-guard: the i++ -> i-- mutant would hang; the guard must throw instead.
Demo("SumTo(5)  [expect 15]", M("SumTo"), new object[] { 5 }, byMethod["SumTo"]);

// ---------------------------------------------------------------------------
// 3. Operator parity: dnlib scan vs the PRODUCTION Cecil scanner (src/Mutator).
// ---------------------------------------------------------------------------
Console.WriteLine("\n=== Operator parity: dnlib scan vs production Cecil scan ===");
CompareScanners("E15_Target", input);
CompareScanners("SampleLib", Dll("SampleLib.dll"));

// ---------------------------------------------------------------------------
// 4. PDB PRESERVATION — the dnlib win. Reopen the woven assembly's own PDB and
//    show the mutated method still maps to real source lines. On the Cecil path
//    this file does not exist (CecilInstrumenter deletes it after weaving).
// ---------------------------------------------------------------------------
Console.WriteLine("\n=== PDB preservation through the weave (dnlib) ===");
ProvePdbSurvives(output, "SafeDivide");

Console.WriteLine("\n=== done ===");
return;

// ===========================================================================
// helpers
// ===========================================================================

static List<DnMutant> WeaveAssembly(string input, string output, out int methods)
{
    var mod = Dnl.Load(input);
    if (mod.PdbState is null) mod.LoadPdb();   // Load usually auto-loads it
    var mutants = DnlibScanner.Scan(mod);
    DnlibSchemataWriter.Weave(mod, mutants);
    var opts = new ModuleWriterOptions(mod) { WritePdb = true };   // <-- keep symbols
    mod.Write(output, opts);
    methods = mutants.Select(m => m.Method).Distinct().Count();
    return mutants;
}

static void Demo(string title, MethodInfo method, object[] args, List<DnMutant> mutants)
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

// Diff the dnlib scan against the production Cecil MutationScanner on the SAME dll.
static void CompareScanners(string name, string dllPath)
{
    var dnMod = Dnl.Load(dllPath);
    var dn = DnlibScanner.Scan(dnMod);

    using var cecilMod = Cecil.ModuleDefinition.ReadModule(dllPath, new Cecil.ReaderParameters { InMemory = true });
    var cecil = MutationScanner.Scan(cecilMod);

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

    var dKey = Key(dn.Select(m => (m.Method.Name.String, m.Operator, m.Symbol)));
    var cKey = Key(cecil.Select(m => (m.Method.Name, m.Operator, m.Symbol)));

    var all = dKey.Keys.Union(cKey.Keys).OrderBy(k => k).ToList();
    int agree = 0, dOnly = 0, cOnly = 0;
    var diffs = new List<string>();
    foreach (var k in all)
    {
        dKey.TryGetValue(k, out var d);
        cKey.TryGetValue(k, out var c);
        if (d == c) { agree += d; }
        else
        {
            if (d > c) dOnly += d - c; else cOnly += c - d;
            diffs.Add($"      {k}  dnlib={d} cecil={c}");
        }
    }

    Console.WriteLine($"\n  {name}: dnlib={dn.Count} cecil={cecil.Count}  " +
                      $"agreeing={agree} dnlib-only={dOnly} cecil-only={cOnly}");
    if (diffs.Count > 0)
        foreach (var x in diffs) Console.WriteLine(x);
    else
        Console.WriteLine("    exact match.");
}

// Reopen the WOVEN assembly's own PDB and show the mutated method still maps to
// real source. This is the file the Cecil path throws away.
static void ProvePdbSurvives(string wovenDll, string methodName)
{
    var mod = Dnl.Load(wovenDll);
    if (mod.PdbState is null) mod.LoadPdb();
    var method = mod.GetTypes()
        .SelectMany(t => t.Methods)
        .First(m => m.Name == methodName && m.HasBody);

    var pts = method.Body.Instructions
        .Where(i => i.SequencePoint is { } sp && sp.StartLine != 0xFEEFEE)
        .Select(i => i.SequencePoint!)
        .ToList();

    if (pts.Count == 0)
    {
        Console.WriteLine($"  {methodName}: NO sequence points survived (would match the Cecil delete-the-pdb behaviour).");
        return;
    }

    var doc = Path.GetFileName(pts[0].Document.Url);
    var lines = pts.Select(p => p.StartLine).Distinct().OrderBy(x => x).ToList();
    Console.WriteLine($"  {methodName}: {pts.Count} sequence points survived the weave, " +
                      $"mapping to {doc} lines {string.Join(", ", lines)}.");
    Console.WriteLine("  => the woven assembly ships a VALID PDB. Cecil forces us to delete it (CecilInstrumenter.cs:57-58).");
}

/// <summary>Loads the instrumented assembly in isolation but defers Mutator.Runtime
/// and framework assemblies to the default context, so the active-mutant field is
/// shared with this host.</summary>
file sealed class SharedRuntimeContext() : AssemblyLoadContext("instrumented", isCollectible: true)
{
    protected override Assembly? Load(AssemblyName name) => null;
}

/// <summary>dnlib loads with a shared <see cref="ModuleContext"/> whose assembly
/// resolver can reach the running framework dir — needed so
/// <c>ResolveTypeDef()</c> finds <c>System.Linq.Enumerable</c> for the LINQ
/// sibling swap (Cecil's default resolver does this for us; dnlib's must be told).</summary>
file static class Dnl
{
    private static readonly ModuleContext Ctx = Build();

    public static ModuleDefMD Load(string path) => ModuleDefMD.Load(path, Ctx);

    private static ModuleContext Build()
    {
        // The ModuleContext(IAssemblyResolver) ctor also wires up the type-level
        // Resolver; building it by hand (as `new ModuleContext()` + set resolver)
        // leaves Context.Resolver null and TypeRef.ResolveTypeDef() silently no-ops.
        var resolver = new AssemblyResolver { EnableTypeDefCache = true };
        var ctx = new ModuleContext(resolver);
        resolver.DefaultModuleContext = ctx;
        // The shared-framework dir (System.Linq.dll, System.Runtime.dll, ...).
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        resolver.PreSearchPaths.Add(runtimeDir);
        return ctx;
    }
}
