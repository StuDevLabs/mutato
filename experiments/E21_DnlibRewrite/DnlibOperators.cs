using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace E21_DnlibRewrite;

/// <summary>One replacement a mutation operator offers at an IL instruction.</summary>
public sealed record DnKind(
    string Operator,
    string Symbol,
    Func<Instruction, ModuleDef, IEnumerable<Instruction>> Build);

/// <summary>
/// A line-for-line port of <c>Mutator.MutationOperators</c> onto dnlib, to prove
/// the operator layer moves across with essentially no conceptual change: dnlib's
/// <see cref="OpCodes"/> share ECMA names/values with Cecil, so the only edits are
/// the operand types — <see cref="IMethod"/>/<see cref="IField"/> instead of
/// Cecil's <c>MethodReference</c>, and <see cref="MethodSpec"/> instead of
/// <c>GenericInstanceMethod</c> for the LINQ sibling swap.
/// </summary>
public static class DnlibOperators
{
    public static bool NumericLiterals = false;

    public static IEnumerable<DnKind> For(IList<Instruction> instrs, int i, MethodDef method)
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
    private static IEnumerable<DnKind> Arithmetic(Instruction i)
    {
        var op = i.OpCode.Code;
        if (op == Code.Add) yield return new("Arithmetic", "+ -> -", (_, _) => One(OpCodes.Sub));
        else if (op == Code.Sub) yield return new("Arithmetic", "- -> +", (_, _) => One(OpCodes.Add));
        else if (op == Code.Mul) yield return new("Arithmetic", "* -> /", (_, _) => One(OpCodes.Div));
        else if (op == Code.Div) yield return new("Arithmetic", "/ -> *", (_, _) => One(OpCodes.Mul));
        else if (op == Code.Rem) yield return new("Arithmetic", "% -> *", (_, _) => One(OpCodes.Mul));
    }

    // ---- comparisons that compile to cgt/clt/ceq --------------------------
    private static IEnumerable<DnKind> Comparison(Instruction i)
    {
        var op = i.OpCode.Code;
        if (op == Code.Cgt || op == Code.Cgt_Un)
        {
            yield return new("Comparison", "> -> <", (_, _) => One(OpCodes.Clt));
            yield return new("Comparison", "> -> >= (boundary)", (_, _) => Gte());
        }
        else if (op == Code.Clt || op == Code.Clt_Un)
        {
            yield return new("Comparison", "< -> >", (_, _) => One(OpCodes.Cgt));
            yield return new("Comparison", "< -> <= (boundary)", (_, _) => Lte());
        }
        else if (op == Code.Ceq)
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
    private static readonly (Code from, OpCode to, string sym)[] BranchMap =
    {
        (Code.Blt, OpCodes.Ble, "< -> <= (boundary)"), (Code.Blt_S, OpCodes.Ble, "< -> <= (boundary)"),
        (Code.Ble, OpCodes.Blt, "<= -> < (boundary)"), (Code.Ble_S, OpCodes.Blt, "<= -> < (boundary)"),
        (Code.Bgt, OpCodes.Bge, "> -> >= (boundary)"), (Code.Bgt_S, OpCodes.Bge, "> -> >= (boundary)"),
        (Code.Bge, OpCodes.Bgt, ">= -> > (boundary)"), (Code.Bge_S, OpCodes.Bgt, ">= -> > (boundary)"),
        (Code.Beq, OpCodes.Bne_Un, "== -> !="), (Code.Beq_S, OpCodes.Bne_Un, "== -> !="),
        (Code.Bne_Un, OpCodes.Beq, "!= -> =="), (Code.Bne_Un_S, OpCodes.Beq, "!= -> =="),
        (Code.Brtrue, OpCodes.Brfalse, "if -> if-not"), (Code.Brtrue_S, OpCodes.Brfalse, "if -> if-not"),
        (Code.Brfalse, OpCodes.Brtrue, "if-not -> if"), (Code.Brfalse_S, OpCodes.Brtrue, "if-not -> if"),
    };

    private static IEnumerable<DnKind> Branches(Instruction i)
    {
        foreach (var (from, to, sym) in BranchMap)
            if (i.OpCode.Code == from)
                yield return new("Branch", sym, (o, _) => new[] { Instruction.Create(to, (Instruction)o.Operand) });
    }

    // ---- bitwise / logical and-or ----------------------------------------
    private static IEnumerable<DnKind> BitwiseLogical(Instruction i)
    {
        if (i.OpCode.Code == Code.And) yield return new("Logical", "& -> |", (_, _) => One(OpCodes.Or));
        else if (i.OpCode.Code == Code.Or) yield return new("Logical", "| -> &", (_, _) => One(OpCodes.And));
    }

    // ---- string literals: "x" -> "" (or a marker if already empty) --------
    private static IEnumerable<DnKind> Strings(Instruction i)
    {
        if (i.OpCode.Code != Code.Ldstr) yield break;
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

    private static IEnumerable<DnKind> LinqMethods(Instruction i)
    {
        if (i.OpCode.Code != Code.Call && i.OpCode.Code != Code.Callvirt) yield break;
        if (i.Operand is not IMethod m || m.DeclaringType?.FullName != "System.Linq.Enumerable") yield break;
        if (!LinqSwaps.TryGetValue(m.Name, out var targets)) yield break;
        foreach (var t in targets)
        {
            if (FindSibling(m, t, null) is null) continue;
            yield return new("Linq", $"{m.Name}() -> {t}()",
                (o, mod) => new[] { Instruction.Create(o.OpCode, FindSibling((IMethod)o.Operand, t, mod)!) });
            yield break; // one swap per call, like Stryker
        }
    }

    /// <summary>dnlib analogue of the Cecil <c>FindSibling</c>: same-arity,
    /// same-parameter-count sibling overload on the call's declaring type,
    /// re-instantiated with the call's generic arguments via a
    /// <see cref="MethodSpec"/>.</summary>
    private static IMethod? FindSibling(IMethod orig, string targetName, ModuleDef? module)
    {
        var dt = orig.DeclaringType?.ResolveTypeDef();
        if (dt is null) return null;
        var spec = orig as MethodSpec;
        var genArgs = spec?.GenericInstMethodSig?.GenericArguments;
        int garity = genArgs?.Count ?? 0;
        int paramCount = orig.MethodSig.Params.Count;

        foreach (var cand in dt.Methods)
        {
            if (cand.Name != targetName || !cand.IsStatic) continue;
            if (cand.MethodSig.Params.Count != paramCount) continue;
            if (cand.GenericParameters.Count != garity) continue;
            if (module is null) return cand; // existence probe

            var importer = new Importer(module);
            var mref = importer.Import(cand);
            if (garity == 0) return mref;
            var imported = new List<TypeSig>(garity);
            foreach (var ga in genArgs!) imported.Add(importer.Import(ga));
            return new MethodSpecUser((IMethodDefOrRef)mref, new GenericInstMethodSig(imported));
        }
        return null;
    }

    // ---- statement removal: drop a void call (pop its arguments) ----------
    private static IEnumerable<DnKind> CallRemoval(Instruction i)
    {
        if (i.OpCode.Code != Code.Call && i.OpCode.Code != Code.Callvirt) yield break;
        if (i.Operand is not IMethod m) yield break;
        if (m.MethodSig.RetType.FullName != "System.Void") yield break;    // only void = a statement
        if (m.Name == ".ctor") yield break;
        int argc = m.MethodSig.Params.Count + (m.MethodSig.HasThis ? 1 : 0);
        yield return new("BlockRemoval", $"remove {m.Name}()",
            (_, _) => Enumerable.Range(0, argc).Select(_ => Instruction.Create(OpCodes.Pop)).ToArray());
    }

    // ---- literals: boolean flip in bool context, else off-by-one ----------
    private static IEnumerable<DnKind> Literals(IList<Instruction> instrs, int i, MethodDef method)
    {
        var instr = instrs[i];
        if (!TryGetI4(instr, out int v)) yield break;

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

    private static bool IsBoolReturnLiteral(IList<Instruction> instrs, int i, MethodDef method)
    {
        if (method.ReturnType.FullName != "System.Boolean") return false;
        return i + 1 < instrs.Count && instrs[i + 1].OpCode.Code == Code.Ret;
    }

    private static Instruction Ldc(int v) => Instruction.Create(OpCodes.Ldc_I4, v);
    private static string Trunc(string s) => s.Length <= 16 ? s : s[..16] + "…";

    public static bool TryGetI4(Instruction i, out int value)
    {
        switch (i.OpCode.Code)
        {
            case Code.Ldc_I4_M1: value = -1; return true;
            case Code.Ldc_I4_0: value = 0; return true;
            case Code.Ldc_I4_1: value = 1; return true;
            case Code.Ldc_I4_2: value = 2; return true;
            case Code.Ldc_I4_3: value = 3; return true;
            case Code.Ldc_I4_4: value = 4; return true;
            case Code.Ldc_I4_5: value = 5; return true;
            case Code.Ldc_I4_6: value = 6; return true;
            case Code.Ldc_I4_7: value = 7; return true;
            case Code.Ldc_I4_8: value = 8; return true;
            case Code.Ldc_I4_S: value = (sbyte)i.Operand; return true;
            case Code.Ldc_I4: value = (int)i.Operand; return true;
            default: value = 0; return false;
        }
    }
}
