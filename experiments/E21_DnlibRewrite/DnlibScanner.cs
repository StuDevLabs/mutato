using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace E21_DnlibRewrite;

/// <summary>dnlib counterpart of <c>Mutator.CecilMutant</c>: holds a direct
/// reference to the target <see cref="Instruction"/> and its owning
/// <see cref="MethodDef"/>.</summary>
public sealed class DnMutant
{
    public required int Id { get; set; }
    public required MethodDef Method { get; init; }
    public required Instruction Target { get; init; }
    public required string Operator { get; init; }
    public required string Symbol { get; init; }
    public required Func<Instruction, ModuleDef, IEnumerable<Instruction>> Build { get; init; }
}

/// <summary>dnlib port of <c>Mutator.MutationScanner</c>. Identical control flow;
/// only the type names change (TypeDef/MethodDef/Instruction).</summary>
public static class DnlibScanner
{
    public static List<DnMutant> Scan(ModuleDef module, Func<TypeDef, bool>? typeFilter = null)
    {
        var mutants = new List<DnMutant>();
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
                    foreach (var kind in DnlibOperators.For(instrs, idx, method))
                        mutants.Add(new DnMutant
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

    private static bool IsCompilerGenerated(MethodDef m)
    {
        if (m.Name == "MoveNext" || m.Name == "SetStateMachine") return true;
        var dt = m.DeclaringType;
        if (dt.Interfaces.Any(i => i.Interface.FullName == "System.Runtime.CompilerServices.IAsyncStateMachine"))
            return true;
        if (dt.Interfaces.Any(i => i.Interface.FullName == "System.Collections.IEnumerator") &&
            dt.HasCustomAttributes &&
            dt.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute"))
            return true;
        return false;
    }

    private static bool IsCompilerNoise(IList<Instruction> instrs, int idx)
    {
        var code = instrs[idx].OpCode.Code;
        if (code != Code.Ldc_I4_0 && code != Code.Ldc_I4_1) return false;
        return idx + 1 < instrs.Count && instrs[idx + 1].OpCode.Code == Code.Ceq;
    }
}
