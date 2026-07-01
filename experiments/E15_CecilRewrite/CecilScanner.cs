using Mono.Cecil;
using Mono.Cecil.Cil;

namespace E15_CecilRewrite;

/// <summary>A discovered mutation, holding a direct reference to the Cecil
/// instruction it targets — no occurrence index needed (unlike the Harmony
/// path, which re-reads IL and must re-find the point by opcode+occurrence).</summary>
public sealed class CecilMutant
{
    public int Id;
    public required MethodDefinition Method;
    public required Instruction Target;
    public required string Operator;
    public required string Symbol;
    public required Func<Instruction, ModuleDefinition, IEnumerable<Instruction>> Build;

    public string Location => $"{Method.DeclaringType.Name}.{Method.Name}";
    public override string ToString() => $"#{Id} {Location}  {Operator}: {Symbol}";
}

/// <summary>
/// Cecil port of <c>src/Mutator/MutationScanner.cs</c>: walk each method body's
/// instructions and apply every operator alternative. Skips the same
/// compiler-generated plumbing and the same <c>ldc.i4.0; ceq</c> noise.
/// </summary>
public static class CecilScanner
{
    public static List<CecilMutant> Scan(ModuleDefinition module)
    {
        var mutants = new List<CecilMutant>();
        int nextId = 1;

        foreach (var type in module.GetTypes())
        {
            if (type.IsInterface) continue;
            foreach (var method in type.Methods)
            {
                if (!method.HasBody || method.Body.Instructions.Count == 0) continue;
                if (IsCompilerGenerated(method)) continue;

                var instrs = method.Body.Instructions;
                for (int idx = 0; idx < instrs.Count; idx++)
                {
                    if (IsCompilerNoise(instrs, idx)) continue;
                    foreach (var kind in CecilOperators.For(instrs[idx]))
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

    // Mirror of the reflection scanner: skip async/iterator state-machine
    // plumbing (MoveNext etc.); DO mutate lambdas / local functions.
    private static bool IsCompilerGenerated(MethodDefinition m)
    {
        if (m.Name is "MoveNext" or "SetStateMachine") return true;
        var dt = m.DeclaringType;
        if (dt.Interfaces.Any(i => i.InterfaceType.FullName == "System.Runtime.CompilerServices.IAsyncStateMachine"))
            return true;
        if (dt.Interfaces.Any(i => i.InterfaceType.FullName == "System.Collections.IEnumerator") &&
            dt.HasCustomAttribute("System.Runtime.CompilerServices.CompilerGeneratedAttribute"))
            return true;
        return false;
    }

    // ldc.i4.{0|1} immediately before a ceq is the compiler's >=/<=/! boolean
    // normaliser — mutating it yields equivalent/nonsensical mutants.
    private static bool IsCompilerNoise(IList<Instruction> instrs, int idx)
    {
        var op = instrs[idx].OpCode;
        if (op != OpCodes.Ldc_I4_0 && op != OpCodes.Ldc_I4_1) return false;
        return idx + 1 < instrs.Count && instrs[idx + 1].OpCode == OpCodes.Ceq;
    }

    private static bool HasCustomAttribute(this TypeDefinition t, string fullName) =>
        t.HasCustomAttributes && t.CustomAttributes.Any(a => a.AttributeType.FullName == fullName);
}
