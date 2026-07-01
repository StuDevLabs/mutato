using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Mutator;

/// <summary>One replacement a mutation operator offers at an IL instruction.</summary>
public sealed record MutationKind(
    string Operator,
    string Symbol,
    Func<Instruction, ModuleDefinition, IEnumerable<Instruction>> Build);

/// <summary>
/// The catalog of mutation operators, expressed over Mono.Cecil instructions.
/// Each inspects an instruction (with neighbourhood + containing method as
/// context) and yields zero or more replacement alternatives. Kept close to
/// Stryker's operator set so results are comparable.
/// </summary>
public static class MutationOperators
{
    /// <summary>
    /// Mutate numeric literals (n -> n±1). Off by default: like Stryker, this is
    /// noisy and produces many equivalent mutants, so it's opt-in. Boolean (0/1
    /// in bool context) flips and string mutations are always on.
    /// </summary>
    public static bool NumericLiterals = false;

    public static IEnumerable<MutationKind> For(IList<Instruction> instrs, int i, MethodDefinition method)
    {
        var instr = instrs[i];
        foreach (var k in Arithmetic(instr)) yield return k;
        foreach (var k in Comparison(instr)) yield return k;
        foreach (var k in Branches(instr)) yield return k;
        foreach (var k in BitwiseLogical(instr)) yield return k;
        foreach (var k in Strings(instr)) yield return k;
        foreach (var k in LinqMethods(instr)) yield return k;
        foreach (var k in CallRemoval(instr)) yield return k;
        foreach (var k in Literals(instrs, i, method)) yield return k;
    }

    private static Instruction[] One(OpCode op) => new[] { Instruction.Create(op) };

    // ---- arithmetic: + - * / % -------------------------------------------
    private static IEnumerable<MutationKind> Arithmetic(Instruction i)
    {
        var op = i.OpCode;
        if (op == OpCodes.Add) yield return new("Arithmetic", "+ -> -", (_, _) => One(OpCodes.Sub));
        else if (op == OpCodes.Sub) yield return new("Arithmetic", "- -> +", (_, _) => One(OpCodes.Add));
        else if (op == OpCodes.Mul) yield return new("Arithmetic", "* -> /", (_, _) => One(OpCodes.Div));
        else if (op == OpCodes.Div) yield return new("Arithmetic", "/ -> *", (_, _) => One(OpCodes.Mul));
        else if (op == OpCodes.Rem) yield return new("Arithmetic", "% -> *", (_, _) => One(OpCodes.Mul));
    }

    // ---- comparisons that compile to cgt/clt/ceq --------------------------
    // NB: only the SIGNED cgt/clt are mutated. The unsigned/unordered variants
    // (cgt.un / clt.un) are what the C# compiler emits for REFERENCE and null
    // checks (`x != null` -> `ldnull; cgt.un`) and for float NaN handling — and
    // signed clt/cgt is INVALID IL on object references. Mutating them produced
    // unverifiable IL (InvalidProgramException) on real code, so they're excluded.
    private static IEnumerable<MutationKind> Comparison(Instruction i)
    {
        var op = i.OpCode;
        if (op == OpCodes.Cgt)
        {
            yield return new("Comparison", "> -> <", (_, _) => One(OpCodes.Clt));
            yield return new("Comparison", "> -> >= (boundary)", (_, _) => Gte());
        }
        else if (op == OpCodes.Clt)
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
    // Both short and long source forms map onto the LONG replacement; the writer
    // runs OptimizeMacros on write to re-shorten where it fits.
    private static readonly (OpCode from, OpCode to, string sym)[] BranchMap =
    {
        (OpCodes.Blt, OpCodes.Ble, "< -> <= (boundary)"), (OpCodes.Blt_S, OpCodes.Ble, "< -> <= (boundary)"),
        (OpCodes.Ble, OpCodes.Blt, "<= -> < (boundary)"), (OpCodes.Ble_S, OpCodes.Blt, "<= -> < (boundary)"),
        (OpCodes.Bgt, OpCodes.Bge, "> -> >= (boundary)"), (OpCodes.Bgt_S, OpCodes.Bge, "> -> >= (boundary)"),
        (OpCodes.Bge, OpCodes.Bgt, ">= -> > (boundary)"), (OpCodes.Bge_S, OpCodes.Bgt, ">= -> > (boundary)"),
        (OpCodes.Beq, OpCodes.Bne_Un, "== -> !="), (OpCodes.Beq_S, OpCodes.Bne_Un, "== -> !="),
        (OpCodes.Bne_Un, OpCodes.Beq, "!= -> =="), (OpCodes.Bne_Un_S, OpCodes.Beq, "!= -> =="),
        // condition negation (one mutant per branch — NOT force-true/false, which
        // over-generates badly at IL since every lowered && / null-check is a branch).
        (OpCodes.Brtrue, OpCodes.Brfalse, "if -> if-not"), (OpCodes.Brtrue_S, OpCodes.Brfalse, "if -> if-not"),
        (OpCodes.Brfalse, OpCodes.Brtrue, "if-not -> if"), (OpCodes.Brfalse_S, OpCodes.Brtrue, "if-not -> if"),
    };

    private static IEnumerable<MutationKind> Branches(Instruction i)
    {
        foreach (var (from, to, sym) in BranchMap)
            if (i.OpCode == from)
                yield return new("Branch", sym, (o, _) => new[] { Instruction.Create(to, (Instruction)o.Operand) });
    }

    // ---- bitwise / logical and-or ----------------------------------------
    private static IEnumerable<MutationKind> BitwiseLogical(Instruction i)
    {
        if (i.OpCode == OpCodes.And) yield return new("Logical", "& -> |", (_, _) => One(OpCodes.Or));
        else if (i.OpCode == OpCodes.Or) yield return new("Logical", "| -> &", (_, _) => One(OpCodes.And));
    }

    // ---- string literals: "x" -> "" (or a marker if already empty) --------
    private static IEnumerable<MutationKind> Strings(Instruction i)
    {
        if (i.OpCode != OpCodes.Ldstr) yield break;
        var s = i.Operand as string ?? "";
        var repl = s.Length == 0 ? "Stryker was here!" : "";
        yield return new("String", $"\"{Trunc(s)}\" -> \"{Trunc(repl)}\"",
            (_, _) => new[] { Instruction.Create(OpCodes.Ldstr, repl) });
    }

    // ---- LINQ method mutation: swap the call target to a sibling ----------
    private static readonly Dictionary<string, string[]> LinqSwaps = new()
    {
        ["First"] = new[] { "Last", "Single", "FirstOrDefault" },
        ["FirstOrDefault"] = new[] { "LastOrDefault", "First" },
        ["Last"] = new[] { "First", "Single", "LastOrDefault" },
        ["LastOrDefault"] = new[] { "FirstOrDefault", "Last" },
        ["Single"] = new[] { "First", "Last" },
        ["SingleOrDefault"] = new[] { "FirstOrDefault", "LastOrDefault" },
        ["Min"] = new[] { "Max" },
        ["Max"] = new[] { "Min" },
        ["Sum"] = new[] { "Max", "Min" },
        ["Average"] = new[] { "Sum" },
        ["Count"] = new[] { "LongCount" },
        ["OrderBy"] = new[] { "OrderByDescending" },
        ["OrderByDescending"] = new[] { "OrderBy" },
        ["ThenBy"] = new[] { "ThenByDescending" },
        ["ThenByDescending"] = new[] { "ThenBy" },
        ["Any"] = new[] { "All" },
        ["All"] = new[] { "Any" },
        ["Skip"] = new[] { "Take" },
        ["Take"] = new[] { "Skip" },
        ["SkipWhile"] = new[] { "TakeWhile" },
        ["TakeWhile"] = new[] { "SkipWhile" },
    };

    private static IEnumerable<MutationKind> LinqMethods(Instruction i)
    {
        if (i.OpCode != OpCodes.Call && i.OpCode != OpCodes.Callvirt) yield break;
        if (i.Operand is not MethodReference m || m.DeclaringType.FullName != "System.Linq.Enumerable") yield break;
        if (!LinqSwaps.TryGetValue(m.Name, out var targets)) yield break;
        foreach (var t in targets)
        {
            // Resolve eagerly against the original ref so we only offer a swap that
            // actually has a matching sibling overload.
            if (FindSibling(m, t) is null) continue;
            yield return new("Linq", $"{m.Name}() -> {t}()",
                (o, mod) => new[] { Instruction.Create(o.OpCode, FindSibling((MethodReference)o.Operand, t, mod)!) });
            yield break; // one swap per call, like Stryker
        }
    }

    /// <summary>Find a same-arity, same-parameter-count sibling overload named
    /// <paramref name="targetName"/> on the call's declaring type, instantiated
    /// with the original call's generic arguments. <paramref name="module"/> is
    /// required to import the result; pass null just to probe existence.</summary>
    private static MethodReference? FindSibling(MethodReference orig, string targetName, ModuleDefinition? module = null)
    {
        var dt = orig.DeclaringType.Resolve();
        if (dt is null) return null;
        var gim = orig as GenericInstanceMethod;
        int garity = gim?.GenericArguments.Count ?? 0;

        foreach (var cand in dt.Methods)
        {
            if (cand.Name != targetName || !cand.IsStatic) continue;
            if (cand.Parameters.Count != orig.Parameters.Count) continue;
            if (cand.GenericParameters.Count != garity) continue;
            if (module is null) return cand; // existence probe
            var mref = module.ImportReference(cand);
            if (garity == 0) return mref;
            var inst = new GenericInstanceMethod(mref);
            foreach (var ga in gim!.GenericArguments) inst.GenericArguments.Add(module.ImportReference(ga));
            return inst;
        }
        return null;
    }

    // ---- statement removal: drop a void call (pop its arguments) ----------
    private static IEnumerable<MutationKind> CallRemoval(Instruction i)
    {
        if (i.OpCode != OpCodes.Call && i.OpCode != OpCodes.Callvirt) yield break;
        if (i.Operand is not MethodReference m) yield break;
        if (m.ReturnType.FullName != "System.Void") yield break;          // only void = a statement
        if (m.Name == ".ctor") yield break;
        int argc = m.Parameters.Count + (m.HasThis ? 1 : 0);
        yield return new("BlockRemoval", $"remove {m.Name}()",
            (_, _) => Enumerable.Range(0, argc).Select(_ => Instruction.Create(OpCodes.Pop)).ToArray());
    }

    // ---- literals: boolean flip in bool context, else off-by-one ----------
    private static IEnumerable<MutationKind> Literals(IList<Instruction> instrs, int i, MethodDefinition method)
    {
        var instr = instrs[i];
        if (!TryGetI4(instr, out int v)) yield break;

        // Boolean context: a 0/1 returned from a bool method -> flip only, to avoid
        // nonsensical "true -> 2" mutants that survive as equivalents.
        if ((v == 0 || v == 1) && IsBoolReturnLiteral(instrs, i, method))
        {
            yield return new("Boolean", $"{v != 0} -> {v == 0}",
                (_, _) => new[] { Instruction.Create(v == 0 ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0) });
            yield break;
        }

        if (!NumericLiterals) yield break;
        yield return new("Literal", $"{v} -> {v + 1}", (_, _) => new[] { Ldc(v + 1) });
        yield return new("Literal", $"{v} -> {v - 1}", (_, _) => new[] { Ldc(v - 1) });
    }

    private static bool IsBoolReturnLiteral(IList<Instruction> instrs, int i, MethodDefinition method)
    {
        if (method.ReturnType.FullName != "System.Boolean") return false;
        return i + 1 < instrs.Count && instrs[i + 1].OpCode == OpCodes.Ret;
    }

    private static Instruction Ldc(int v) => Instruction.Create(OpCodes.Ldc_I4, v);
    private static string Trunc(string s) => s.Length <= 16 ? s : s[..16] + "…";

    public static bool TryGetI4(Instruction i, out int value)
    {
        var op = i.OpCode;
        if (op == OpCodes.Ldc_I4_M1) { value = -1; return true; }
        if (op == OpCodes.Ldc_I4_0) { value = 0; return true; }
        if (op == OpCodes.Ldc_I4_1) { value = 1; return true; }
        if (op == OpCodes.Ldc_I4_2) { value = 2; return true; }
        if (op == OpCodes.Ldc_I4_3) { value = 3; return true; }
        if (op == OpCodes.Ldc_I4_4) { value = 4; return true; }
        if (op == OpCodes.Ldc_I4_5) { value = 5; return true; }
        if (op == OpCodes.Ldc_I4_6) { value = 6; return true; }
        if (op == OpCodes.Ldc_I4_7) { value = 7; return true; }
        if (op == OpCodes.Ldc_I4_8) { value = 8; return true; }
        if (op == OpCodes.Ldc_I4_S) { value = (sbyte)i.Operand; return true; }
        if (op == OpCodes.Ldc_I4) { value = (int)i.Operand; return true; }
        value = 0; return false;
    }
}
