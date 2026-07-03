using Mono.Cecil;
using Mono.Cecil.Cil;
using Mutator;

// ============================================================================
// E20 — quantify the two warm-model hazards on real Polly.Core (static analysis
// only, no execution):
//   (1) static-init blind spot: mutants whose method is a .cctor (run once at
//       type load, can't be flipped by ActiveId in a warm process).
//   (2) crash class: mutants in methods that can uncatchably terminate the host
//       (Environment.FailFast/Exit, Debug.Assert/Trace.Fail, or direct recursion
//       -> StackOverflow risk). These are the mutants a warm host can't safely
//       run without process isolation.
// ============================================================================

var polly = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
    "..", "..", "..", "..", "..", ".external", "Polly",
    "artifacts", "bin", "Polly.Core.Tests", "debug_net8.0", "Polly.Core.dll"));

bool hasPdb = File.Exists(Path.ChangeExtension(polly, ".pdb"));
using var module = ModuleDefinition.ReadModule(polly, new ReaderParameters { InMemory = true, ReadSymbols = hasPdb });

Report("Polly.Core (ALL types)", MutationScanner.Scan(module));
Report("Polly.Core -> RetryHelper", MutationScanner.Scan(module, td => td.FullName == "Polly.Retry.RetryHelper"));

static void Report(string label, List<CecilMutant> mutants)
{
    var cctor = mutants.Where(m => m.Method.Name == ".cctor").ToList();
    var assert = mutants.Where(m => CallsAny(m.Method, IsAssertLike)).ToList();       // handled in-proc (throwing listener)
    var failFast = mutants.Where(m => CallsAny(m.Method, IsFailFast)).ToList();        // genuinely uncatchable
    var recursive = mutants.Where(m => IsDirectlyRecursive(m.Method)).ToList();        // StackOverflow risk

    // What TRULY needs a cold/isolated process now that the engine ships an
    // in-proc recursion guard (EnsureSufficientExecutionStack) and a Debug.Assert
    // throwing listener: only .cctor (can't flip warm) + real FailFast/Exit.
    var needsCold = mutants.Where(m => m.Method.Name == ".cctor" || CallsAny(m.Method, IsFailFast)).ToList();

    Console.WriteLine($"\n### {label}: {mutants.Count} mutants");
    Line("static-init (.cctor) — cold-only", cctor, mutants.Count,
        $"types: {string.Join(", ", cctor.Select(m => m.Method.DeclaringType.Name).Distinct().Take(8))}");
    Line("Debug.Assert/Trace (in-proc: listener)", assert, mutants.Count, "handled warm");
    Line("directly-recursive (in-proc: stack guard)", recursive, mutants.Count, "handled warm");
    Line("Environment.FailFast/Exit (uncatchable)", failFast, mutants.Count, "-> cold");
    Line("=> TRULY need cold/isolated", needsCold, mutants.Count, "");
    Console.WriteLine($"    warm-eligible: {mutants.Count - needsCold.Count} / {mutants.Count} " +
                      $"({100.0 * (mutants.Count - needsCold.Count) / Math.Max(1, mutants.Count):F1}%)");
}

static void Line(string name, List<CecilMutant> set, int total, string extra) =>
    Console.WriteLine($"    {name,-34} {set.Count,4}  ({100.0 * set.Count / Math.Max(1, total),4:F1}%)  {extra}");

static bool CallsAny(MethodDefinition md, Func<MethodReference, bool> pred)
{
    if (!md.HasBody) return false;
    foreach (var i in md.Body.Instructions)
        if ((i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && i.Operand is MethodReference mr && pred(mr))
            return true;
    return false;
}

static bool IsFailFast(MethodReference mr) =>
    mr.DeclaringType.FullName == "System.Environment" && mr.Name is "FailFast" or "Exit";

static bool IsAssertLike(MethodReference mr)
{
    var dt = mr.DeclaringType.FullName;
    return (dt == "System.Diagnostics.Debug" && mr.Name == "Assert")
        || (dt == "System.Diagnostics.Trace" && mr.Name is "Fail" or "Assert");
}

static bool IsDirectlyRecursive(MethodDefinition md)
{
    if (!md.HasBody) return false;
    foreach (var i in md.Body.Instructions)
        if ((i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && i.Operand is MethodReference mr &&
            mr.Name == md.Name && mr.DeclaringType.FullName == md.DeclaringType.FullName &&
            mr.Parameters.Count == md.Parameters.Count)
            return true;
    return false;
}
