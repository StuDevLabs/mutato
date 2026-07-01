using Mono.Cecil;
using Mono.Cecil.Cil;

namespace E15_CecilRewrite;

/// <summary>One replacement a mutation operator offers at a Cecil instruction.</summary>
public sealed record CecilKind(
    string Operator,
    string Symbol,
    Func<Instruction, ModuleDefinition, IEnumerable<Instruction>> Build);

/// <summary>
/// Cecil-native port of the engine's operator catalog (<c>src/Mutator/MutationOperators.cs</c>).
/// Mono.Cecil.Cil.OpCodes share names + ECMA byte values with
/// System.Reflection.Emit.OpCodes, so this is a near-mechanical mirror — the
/// point of the spike is to prove that mapping holds end-to-end. Replacements
/// are built as fresh <see cref="Instruction"/>s; the writer splices them in.
/// </summary>
public static class CecilOperators
{
    /// <summary>Off by default, exactly like the Harmony engine (noisy / equivalent-prone).</summary>
    public static bool NumericLiterals = false;

    public static IEnumerable<CecilKind> For(Instruction instr)
    {
        foreach (var k in Arithmetic(instr)) yield return k;
        foreach (var k in Comparison(instr)) yield return k;
        foreach (var k in Branches(instr)) yield return k;
        foreach (var k in BitwiseLogical(instr)) yield return k;
        foreach (var k in Strings(instr)) yield return k;
        foreach (var k in CallRemoval(instr)) yield return k;
    }

    private static Instruction[] One(OpCode op) => new[] { Instruction.Create(op) };

    // ---- arithmetic: + - * / % -------------------------------------------
    private static IEnumerable<CecilKind> Arithmetic(Instruction i)
    {
        var op = i.OpCode;
        if (op == OpCodes.Add) yield return new("Arithmetic", "+ -> -", (_, _) => One(OpCodes.Sub));
        else if (op == OpCodes.Sub) yield return new("Arithmetic", "- -> +", (_, _) => One(OpCodes.Add));
        else if (op == OpCodes.Mul) yield return new("Arithmetic", "* -> /", (_, _) => One(OpCodes.Div));
        else if (op == OpCodes.Div) yield return new("Arithmetic", "/ -> *", (_, _) => One(OpCodes.Mul));
        else if (op == OpCodes.Rem) yield return new("Arithmetic", "% -> *", (_, _) => One(OpCodes.Mul));
    }

    // ---- comparisons that compile to cgt/clt/ceq --------------------------
    private static IEnumerable<CecilKind> Comparison(Instruction i)
    {
        var op = i.OpCode;
        if (op == OpCodes.Cgt || op == OpCodes.Cgt_Un)
        {
            yield return new("Comparison", "> -> <", (_, _) => One(OpCodes.Clt));
            yield return new("Comparison", "> -> >= (boundary)", (_, _) => Gte());
        }
        else if (op == OpCodes.Clt || op == OpCodes.Clt_Un)
        {
            yield return new("Comparison", "< -> >", (_, _) => One(OpCodes.Cgt));
            yield return new("Comparison", "< -> <= (boundary)", (_, _) => Lte());
        }
        else if (op == OpCodes.Ceq)
        {
            yield return new("Equality", "== -> !=", (_, _) => new[]
            {
                Instruction.Create(OpCodes.Ceq),
                Instruction.Create(OpCodes.Ldc_I4_0),
                Instruction.Create(OpCodes.Ceq),
            });
        }
    }

    private static Instruction[] Gte() => new[]
        { Instruction.Create(OpCodes.Clt), Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Ceq) };
    private static Instruction[] Lte() => new[]
        { Instruction.Create(OpCodes.Cgt), Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Ceq) };

    // ---- conditional branches (from comparisons) --------------------------
    // Map both short and long source forms onto the LONG replacement opcode;
    // the writer runs OptimizeMacros at the end to re-shorten where it fits.
    private static readonly (OpCode from, OpCode to, string sym)[] BranchMap =
    {
        (OpCodes.Blt, OpCodes.Ble, "< -> <= (boundary)"), (OpCodes.Blt_S, OpCodes.Ble, "< -> <= (boundary)"),
        (OpCodes.Ble, OpCodes.Blt, "<= -> < (boundary)"), (OpCodes.Ble_S, OpCodes.Blt, "<= -> < (boundary)"),
        (OpCodes.Bgt, OpCodes.Bge, "> -> >= (boundary)"), (OpCodes.Bgt_S, OpCodes.Bge, "> -> >= (boundary)"),
        (OpCodes.Bge, OpCodes.Bgt, ">= -> > (boundary)"), (OpCodes.Bge_S, OpCodes.Bgt, ">= -> > (boundary)"),
        (OpCodes.Beq, OpCodes.Bne_Un, "== -> !="), (OpCodes.Beq_S, OpCodes.Bne_Un, "== -> !="),
        (OpCodes.Bne_Un, OpCodes.Beq, "!= -> =="), (OpCodes.Bne_Un_S, OpCodes.Beq, "!= -> =="),
        (OpCodes.Brtrue, OpCodes.Brfalse, "if -> if-not"), (OpCodes.Brtrue_S, OpCodes.Brfalse, "if -> if-not"),
        (OpCodes.Brfalse, OpCodes.Brtrue, "if-not -> if"), (OpCodes.Brfalse_S, OpCodes.Brtrue, "if-not -> if"),
    };

    private static IEnumerable<CecilKind> Branches(Instruction i)
    {
        foreach (var (from, to, sym) in BranchMap)
            if (i.OpCode == from)
                yield return new("Branch", sym, (o, _) => new[] { Instruction.Create(to, (Instruction)o.Operand) });
    }

    // ---- bitwise / logical and-or ----------------------------------------
    private static IEnumerable<CecilKind> BitwiseLogical(Instruction i)
    {
        if (i.OpCode == OpCodes.And) yield return new("Logical", "& -> |", (_, _) => One(OpCodes.Or));
        else if (i.OpCode == OpCodes.Or) yield return new("Logical", "| -> &", (_, _) => One(OpCodes.And));
    }

    // ---- string literals: "x" -> "" --------------------------------------
    private static IEnumerable<CecilKind> Strings(Instruction i)
    {
        if (i.OpCode != OpCodes.Ldstr) yield break;
        var s = i.Operand as string ?? "";
        var repl = s.Length == 0 ? "Stryker was here!" : "";
        yield return new("String", $"\"{Trunc(s)}\" -> \"{Trunc(repl)}\"",
            (_, _) => new[] { Instruction.Create(OpCodes.Ldstr, repl) });
    }

    // ---- statement removal: drop a void call (pop its arguments) ----------
    private static IEnumerable<CecilKind> CallRemoval(Instruction i)
    {
        if (i.OpCode != OpCodes.Call && i.OpCode != OpCodes.Callvirt) yield break;
        if (i.Operand is not MethodReference m) yield break;
        if (m.ReturnType.FullName != "System.Void") yield break;       // only void = a statement
        if (m.Resolve()?.IsConstructor == true) yield break;
        int argc = m.Parameters.Count + (m.HasThis ? 1 : 0);
        yield return new("BlockRemoval", $"remove {m.Name}()",
            (_, _) => Enumerable.Range(0, argc).Select(_ => Instruction.Create(OpCodes.Pop)).ToArray());
    }

    private static string Trunc(string s) => s.Length <= 16 ? s : s[..16] + "…";
}
