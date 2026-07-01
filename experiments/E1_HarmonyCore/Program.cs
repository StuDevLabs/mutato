using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

// ============================================================================
// E1 — Harmony Core mechanics for mutation testing
//
// Proves three things the whole approach depends on:
//   1. A Harmony *transpiler* can replace a single IL instruction (add -> sub),
//      i.e. inject a mutant into an already-loaded method at runtime.
//   2. The "schemata" pattern: patch a method ONCE with ALL its mutants guarded
//      by a static switch, then flip mutants by writing a static field — no
//      re-patching, no re-JIT. (This is the performance thesis.)
//   3. Coverage instrumentation: each mutation point reports when it executes,
//      so we can learn which tests touch which mutants.
// ============================================================================

Console.WriteLine("=== E1: Harmony core mechanics ===\n");

// The "code under test". Two arithmetic points: (a+b) and (*2).
// We mutate at IL level, so the source is irrelevant beyond providing opcodes.
var calc = new Calculator();
Console.WriteLine($"Baseline:        Compute(10, 3) = {calc.Compute(10, 3)}   (expect (10+3)*2 = 26)");

var harmony = new Harmony("e1.mutation");
var method = typeof(Calculator).GetMethod(nameof(Calculator.Compute))!;

// ---------------------------------------------------------------------------
// Experiment A: naive single-mutant transpiler (add -> sub)
// ---------------------------------------------------------------------------
Console.WriteLine("\n--- A: single-mutant transpiler (add -> sub) ---");
harmony.Patch(method, transpiler: new HarmonyMethod(typeof(NaiveMutator), nameof(NaiveMutator.AddToSub)));
Console.WriteLine($"After add->sub:  Compute(10, 3) = {calc.Compute(10, 3)}   (expect (10-3)*2 = 14)");
harmony.UnpatchAll("e1.mutation");
Console.WriteLine($"After unpatch:   Compute(10, 3) = {calc.Compute(10, 3)}   (expect 26 again)");

// ---------------------------------------------------------------------------
// Experiment B: SCHEMATA — patch once with every mutant, flip via static field
// ---------------------------------------------------------------------------
Console.WriteLine("\n--- B: schemata (patch once, flip static field) ---");

// Declare the mutants for this method. In the real tool these come from an IL
// scan; here we hand-write them to prove the switching mechanic.
//   id 1: the 'add'  (a+b)  -> 'sub'  (a-b)
//   id 2: the 'mul'  (x*2)  -> 'div'  (x/2)
SchemataMutator.Mutants = new()
{
    [1] = new(OpCodes.Add, OpCodes.Sub),
    [2] = new(OpCodes.Mul, OpCodes.Div),
};

var swPatch = Stopwatch.StartNew();
harmony.Patch(method, transpiler: new HarmonyMethod(typeof(SchemataMutator), nameof(SchemataMutator.Schemata)));
swPatch.Stop();
Console.WriteLine($"Patched once with all mutants in {swPatch.Elapsed.TotalMilliseconds:F1} ms\n");

// Now flip mutants by writing a field. No re-patch.
foreach (var active in new[] { 0, 1, 2 })
{
    MutantContext.ActiveId = active;
    MutantContext.ResetCoverage();
    var result = calc.Compute(10, 3);
    var label = active switch { 0 => "none (original)", 1 => "add->sub", 2 => "mul->div", _ => "?" };
    Console.WriteLine($"  ActiveId={active} ({label,-16}) Compute(10,3) = {result,3}   coverage-hit ids: [{string.Join(",", MutantContext.HitIds)}]");
}

// ---------------------------------------------------------------------------
// Experiment C: cost of flipping a mutant vs the original Harmony re-patch
// ---------------------------------------------------------------------------
Console.WriteLine("\n--- C: per-mutant switching cost ---");

const int iters = 1000;

// Schemata flip: just set a field. This is the inner loop of the new approach.
var swFlip = Stopwatch.StartNew();
for (int i = 0; i < iters; i++)
{
    MutantContext.ActiveId = (i % 2) + 1;
    _ = calc.Compute(10, 3);
}
swFlip.Stop();
Console.WriteLine($"  schemata flip + call x{iters}:  {swFlip.Elapsed.TotalMilliseconds,8:F1} ms  ({swFlip.Elapsed.TotalMilliseconds / iters * 1000:F1} us/flip)");

// Re-patch cost: what you'd pay if you Harmony-patched per mutant instead.
MutantContext.ActiveId = 0;
var swRepatch = Stopwatch.StartNew();
for (int i = 0; i < 50; i++) // only 50 — it's slow
{
    var h = new Harmony($"e1.repatch.{i}");
    h.Patch(method, transpiler: new HarmonyMethod(typeof(NaiveMutator), nameof(NaiveMutator.AddToSub)));
    _ = calc.Compute(10, 3);
    h.UnpatchAll($"e1.repatch.{i}");
}
swRepatch.Stop();
Console.WriteLine($"  re-patch + call x50:          {swRepatch.Elapsed.TotalMilliseconds,8:F1} ms  ({swRepatch.Elapsed.TotalMilliseconds / 50:F1} ms/patch)");

Console.WriteLine($"\n  => schemata flip is ~{(swRepatch.Elapsed.TotalMilliseconds / 50) / (swFlip.Elapsed.TotalMilliseconds / iters):F0}x cheaper than re-patching per mutant.");
Console.WriteLine("\n=== E1 done ===");


// ============================================================================
// Code under test
// ============================================================================
public class Calculator
{
    // (a + b) * 2 — two arithmetic mutation points.
    public int Compute(int a, int b)
    {
        var sum = a + b;
        return sum * 2;
    }
}

// ============================================================================
// Shared runtime state the injected IL talks to.
// ============================================================================
public static class MutantContext
{
    // Which mutant is live. 0 = none (original behaviour).
    public static int ActiveId;

    // Coverage: which mutation points executed since the last reset.
    public static readonly HashSet<int> HitIds = new();
    public static void Hit(int id) => HitIds.Add(id);   // called from injected IL
    public static void ResetCoverage() => HitIds.Clear();
}

// ============================================================================
// A: naive transpiler — unconditionally swap the first add for a sub.
// ============================================================================
public static class NaiveMutator
{
    public static IEnumerable<CodeInstruction> AddToSub(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var instr in instructions)
        {
            if (instr.opcode == OpCodes.Add)
                yield return new CodeInstruction(OpCodes.Sub) { labels = instr.labels, blocks = instr.blocks };
            else
                yield return instr;
        }
    }
}

// ============================================================================
// B: schemata transpiler — wrap each mutable opcode with:
//
//     <push mutantId>; call MutantContext.Hit          // coverage
//     ldsfld MutantContext.ActiveId
//     ldc.i4 <mutantId>
//     beq   MUTATED
//     <original opcode>
//     br    DONE
//   MUTATED:
//     <mutated opcode>
//   DONE:
//
// One patch carries every mutant for the method; MutantContext.ActiveId selects.
// ============================================================================
public static class SchemataMutator
{
    public record MutantDef(OpCode Original, OpCode Mutated);

    // Map: mutantId -> definition. Keyed for this prototype by matching the
    // Nth occurrence of Original; here we just assign ids in encounter order.
    public static Dictionary<int, MutantDef> Mutants = new();

    public static IEnumerable<CodeInstruction> Schemata(
        IEnumerable<CodeInstruction> instructions, ILGenerator il)
    {
        var hitMethod = typeof(MutantContext).GetMethod(nameof(MutantContext.Hit))!;
        var activeField = typeof(MutantContext).GetField(nameof(MutantContext.ActiveId))!;

        foreach (var instr in instructions)
        {
            // Find a mutant whose Original opcode matches this instruction and
            // which we haven't emitted yet.
            int matchId = -1;
            foreach (var (id, candidate) in Mutants)
                if (!_emitted.Contains(id) && candidate.Original == instr.opcode)
                {
                    matchId = id;
                    break;
                }

            if (matchId < 0)
            {
                yield return instr; // not a mutation point
                continue;
            }

            _emitted.Add(matchId);
            var def = Mutants[matchId];

            var mutatedLabel = il.DefineLabel();
            var doneLabel = il.DefineLabel();

            // Coverage: Hit(matchId). Preserve any labels that targeted the
            // original instruction by hanging them on the first emitted op.
            var hit1 = new CodeInstruction(OpCodes.Ldc_I4, matchId) { labels = instr.labels };
            yield return hit1;
            yield return new CodeInstruction(OpCodes.Call, hitMethod);

            // if (ActiveId == matchId) goto MUTATED
            yield return new CodeInstruction(OpCodes.Ldsfld, activeField);
            yield return new CodeInstruction(OpCodes.Ldc_I4, matchId);
            yield return new CodeInstruction(OpCodes.Beq, mutatedLabel);

            // original
            yield return new CodeInstruction(def.Original);
            yield return new CodeInstruction(OpCodes.Br, doneLabel);

            // mutated
            var mutated = new CodeInstruction(def.Mutated);
            mutated.labels.Add(mutatedLabel);
            yield return mutated;

            // done: (no-op landing pad)
            var done = new CodeInstruction(OpCodes.Nop);
            done.labels.Add(doneLabel);
            yield return done;
        }

        _emitted.Clear();
    }

    private static readonly HashSet<int> _emitted = new();
}
