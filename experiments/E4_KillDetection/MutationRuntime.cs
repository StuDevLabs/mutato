using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace E4;

// ============================================================================
// Runtime state the injected IL talks to, plus the generic schemata transpiler.
// ============================================================================

public static class MutantContext
{
    /// <summary>0 = original behaviour; otherwise the active mutant id.</summary>
    public static int ActiveId;

    /// <summary>Mutation points executed since the last reset (coverage).</summary>
    public static readonly HashSet<int> Hits = new();
    public static void Hit(int id) { lock (Hits) Hits.Add(id); }   // called from IL
    public static void ResetCoverage() { lock (Hits) Hits.Clear(); }
    public static int[] HitSnapshot() { lock (Hits) return Hits.ToArray(); }
}

/// <summary>One mutation: replace the Occurrence-th <see cref="MatchOp"/> in
/// <see cref="Method"/> with <see cref="Mutated"/> instructions.</summary>
public sealed class Mutant
{
    public int Id { get; init; }
    public required MethodBase Method { get; init; }
    public required OpCode MatchOp { get; init; }
    public int Occurrence { get; init; }            // 0-based, among MatchOp in method
    // Receives the original instruction (to reuse its operand/branch label).
    public required Func<CodeInstruction, IEnumerable<CodeInstruction>> Mutated { get; init; }
    public required string Description { get; init; }

    // Result, filled in by the runner.
    public MutantStatus Status { get; set; } = MutantStatus.Pending;
}

public enum MutantStatus { Pending, Killed, Survived, NoCoverage, Timeout }

/// <summary>Maps a method to the mutants registered against it.</summary>
public static class MutantRegistry
{
    private static readonly Dictionary<MethodBase, List<Mutant>> _byMethod = new();
    public static IReadOnlyList<Mutant> All { get; private set; } = Array.Empty<Mutant>();

    public static void Load(IEnumerable<Mutant> mutants)
    {
        var list = mutants.ToList();
        All = list;
        _byMethod.Clear();
        foreach (var m in list)
        {
            if (!_byMethod.TryGetValue(m.Method, out var l))
                _byMethod[m.Method] = l = new();
            l.Add(m);
        }
    }

    public static List<Mutant> For(MethodBase method) =>
        _byMethod.TryGetValue(method, out var l) ? l : new();

    public static IEnumerable<MethodBase> Methods => _byMethod.Keys;
}

/// <summary>
/// Generic Harmony transpiler. For every instruction that a registered mutant
/// targets, emit:
///     ldc.i4 id ; call MutantContext.Hit          // coverage
///     ldsfld ActiveId ; ldc.i4 id ; beq MUTATED
///     &lt;original&gt; ; br DONE
///   MUTATED: &lt;mutated...&gt;
///   DONE:
/// One patch per method carries all of that method's mutants.
/// </summary>
public static class SchemataTranspiler
{
    private static readonly MethodInfo HitMethod =
        typeof(MutantContext).GetMethod(nameof(MutantContext.Hit))!;
    private static readonly FieldInfo ActiveField =
        typeof(MutantContext).GetField(nameof(MutantContext.ActiveId))!;

    public static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions, ILGenerator il, MethodBase __originalMethod)
    {
        var mutants = MutantRegistry.For(__originalMethod);
        if (mutants.Count == 0)
        {
            foreach (var i in instructions) yield return i;
            yield break;
        }

        var opCounts = new Dictionary<short, int>();

        foreach (var instr in instructions)
        {
            int occ = opCounts.TryGetValue(instr.opcode.Value, out var c) ? c : 0;
            opCounts[instr.opcode.Value] = occ + 1;

            // ALL mutants that target this exact location (there can be many —
            // e.g. x>0 -> x>=0 AND x>0 -> x<0 at the same opcode).
            var here = new List<Mutant>();
            foreach (var m in mutants)
                if (m.MatchOp == instr.opcode && m.Occurrence == occ) here.Add(m);

            if (here.Count == 0)
            {
                yield return instr;
                continue;
            }

            var doneLabel = il.DefineLabel();
            var mutatedLabels = here.Select(_ => il.DefineLabel()).ToArray();

            // Coverage: report every mutant at this point as executed. Carry any
            // incoming labels onto the first emitted instruction.
            bool firstEmit = true;
            foreach (var m in here)
            {
                var ld = new CodeInstruction(OpCodes.Ldc_I4, m.Id);
                if (firstEmit) { ld.labels = instr.labels; firstEmit = false; }
                yield return ld;
                yield return new CodeInstruction(OpCodes.Call, HitMethod);
            }

            // Dispatch: if (ActiveId == id_k) goto MUTATED_k; ... else fall through.
            for (int k = 0; k < here.Count; k++)
            {
                yield return new CodeInstruction(OpCodes.Ldsfld, ActiveField);
                yield return new CodeInstruction(OpCodes.Ldc_I4, here[k].Id);
                yield return new CodeInstruction(OpCodes.Beq, mutatedLabels[k]);
            }

            // Original (fall-through path).
            yield return new CodeInstruction(instr.opcode, instr.operand);
            yield return new CodeInstruction(OpCodes.Br, doneLabel);

            // One mutated block per mutant.
            for (int k = 0; k < here.Count; k++)
            {
                bool first = true;
                foreach (var mi in here[k].Mutated(instr))
                {
                    if (first) { mi.labels.Add(mutatedLabels[k]); first = false; }
                    yield return mi;
                }
                if (first)
                    yield return new CodeInstruction(OpCodes.Nop) { labels = { mutatedLabels[k] } };
                yield return new CodeInstruction(OpCodes.Br, doneLabel);
            }

            // DONE:
            yield return new CodeInstruction(OpCodes.Nop) { labels = { doneLabel } };
        }
    }
}
