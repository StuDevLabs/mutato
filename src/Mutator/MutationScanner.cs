using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Mutator;

/// <summary>
/// A scanned mutation, holding direct references into the live Cecil module — the
/// instruction it targets and the method that owns it — plus the builder that
/// produces its replacement IL. Internal to the engine: the public surface is the
/// <see cref="Mutant"/> POCO that <see cref="CecilInstrumenter"/> emits.
/// </summary>
public sealed class CecilMutant
{
    public required int Id { get; set; }
    public required MethodDefinition Method { get; init; }
    public required Instruction Target { get; init; }
    public required string Operator { get; init; }
    public required string Symbol { get; init; }
    public required Func<Instruction, ModuleDefinition, IEnumerable<Instruction>> Build { get; init; }
}

/// <summary>
/// Discovers mutants by reading each method body's IL with Mono.Cecil and applying
/// every <see cref="MutationOperators"/> alternative. Skips compiler-generated
/// state-machine plumbing and the <c>ldc.i4.0; ceq</c> boolean-normaliser noise.
/// </summary>
public static class MutationScanner
{
    public static List<CecilMutant> Scan(ModuleDefinition module, Func<TypeDefinition, bool>? typeFilter = null)
    {
        var mutants = new List<CecilMutant>();
        int nextId = 1;

        foreach (var type in module.GetTypes())
        {
            if (type.IsInterface || (typeFilter is not null && !typeFilter(type))) continue;

            foreach (var method in type.Methods)
            {
                if (!method.HasBody || method.Body.Instructions.Count == 0) continue;
                if (IsCompilerGenerated(method)) continue;

                var instrs = method.Body.Instructions;
                for (int idx = 0; idx < instrs.Count; idx++)
                {
                    if (IsCompilerNoise(instrs, idx)) continue;
                    // A prefix opcode (constrained./volatile./readonly./unaligned./
                    // no./tail.) must IMMEDIATELY precede its instruction. Splicing
                    // the schemata weave between them is invalid IL, so don't create
                    // a mutation point on a prefixed instruction.
                    if (idx > 0 && instrs[idx - 1].OpCode.OpCodeType == OpCodeType.Prefix) continue;
                    foreach (var kind in MutationOperators.For(instrs, idx, method))
                        mutants.Add(new CecilMutant
                        {
                            Id = nextId++,
                            Method = method,
                            Target = instrs[idx],
                            Operator = kind.Operator,
                            Symbol = kind.Symbol,
                            Build = kind.Build,
                        });
                }
            }
        }
        return mutants;
    }

    // Skip async/iterator state-machine PLUMBING (MoveNext etc.) — mutating that
    // is wrong. But DO mutate lambdas and local functions: they're user logic.
    private static bool IsCompilerGenerated(MethodDefinition m)
    {
        if (m.Name is "MoveNext" or "SetStateMachine") return true;
        var dt = m.DeclaringType;
        if (dt.Interfaces.Any(i => i.InterfaceType.FullName == "System.Runtime.CompilerServices.IAsyncStateMachine"))
            return true;
        if (dt.Interfaces.Any(i => i.InterfaceType.FullName == "System.Collections.IEnumerator") &&
            dt.HasCustomAttributes &&
            dt.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute"))
            return true;
        return false;
    }

    // ldc.i4.{0|1} immediately before a ceq is the compiler's >=/<=/! boolean
    // normaliser — mutating it yields equivalent / nonsensical mutants.
    private static bool IsCompilerNoise(IList<Instruction> instrs, int idx)
    {
        var op = instrs[idx].OpCode;
        if (op != OpCodes.Ldc_I4_0 && op != OpCodes.Ldc_I4_1) return false;
        return idx + 1 < instrs.Count && instrs[idx + 1].OpCode == OpCodes.Ceq;
    }
}
