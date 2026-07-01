using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Mutator;

namespace E21_DnlibRewrite;

/// <summary>
/// dnlib port of <c>Mutator.SchemataWriter</c>. Same weave, same bookkeeping.
/// Two mechanical differences vs Cecil:
///   * dnlib has no <c>ILProcessor</c>; instructions are a plain
///     <see cref="IList{Instruction}"/>, so inserts go through a tiny index-based
///     <see cref="Editor"/> helper instead of <c>InsertBefore/After</c>.
///   * imports go through an <see cref="Importer"/> rather than
///     <c>module.ImportReference</c>.
/// The branch-operand + exception-handler retarget-by-identity is byte-for-byte
/// the same idea — dnlib also models both as direct <see cref="Instruction"/>
/// references, so <see cref="Redirect"/> is unchanged in spirit.
/// </summary>
public static class DnlibSchemataWriter
{
    public static void Weave(ModuleDef module, IReadOnlyList<DnMutant> mutants)
    {
        var importer = new Importer(module);
        IMethod hitRef = importer.Import(typeof(MutantContext).GetMethod(nameof(MutantContext.Hit))!);
        IMethod loopStepRef = importer.Import(typeof(MutantContext).GetMethod(nameof(MutantContext.LoopStep))!);
        IField activeRef = importer.Import(typeof(MutantContext).GetField(nameof(MutantContext.ActiveId))!);

        foreach (var group in mutants.GroupBy(m => m.Method))
            WeaveMethod(group.Key, group.ToList(), module, hitRef, loopStepRef, activeRef);
    }

    private static void WeaveMethod(
        MethodDef method, List<DnMutant> mutants, ModuleDef module,
        IMethod hitRef, IMethod loopStepRef, IField activeRef)
    {
        var body = method.Body;

        // Long-form branches so our inserts can't overflow a short branch.
        body.SimplifyBranches();
        var ed = new Editor(body.Instructions);

        var original = body.Instructions.ToList();
        var indexOf = new Dictionary<Instruction, int>(original.Count);
        for (int i = 0; i < original.Count; i++) indexOf[original[i]] = i;

        var backEdges = new HashSet<Instruction>();
        for (int i = 0; i < original.Count; i++)
        {
            var ins = original[i];
            var fc = ins.OpCode.FlowControl;
            if ((fc == FlowControl.Branch || fc == FlowControl.Cond_Branch) &&
                ins.Operand is Instruction target &&
                indexOf.TryGetValue(target, out var ti) && ti <= i)
                backEdges.Add(ins);
        }

        Local? counter = null;
        if (backEdges.Count > 0)
        {
            counter = new Local(module.CorLibTypes.Int64);
            body.Variables.Add(counter);
            var first = original[0];
            ed.InsertBefore(first, Instruction.Create(OpCodes.Ldc_I4_0));
            ed.InsertBefore(first, Instruction.Create(OpCodes.Conv_I8));
            ed.InsertBefore(first, Instruction.Create(OpCodes.Stloc, counter));
        }

        var byTarget = mutants.GroupBy(m => m.Target).ToDictionary(g => g.Key, g => g.ToList());

        foreach (var orig in original)
        {
            if (counter is not null && backEdges.Contains(orig))
                InsertLoopGuard(ed, body, orig, counter, loopStepRef);

            if (byTarget.TryGetValue(orig, out var here))
                InsertMutationPoint(ed, body, orig, here, module, hitRef, activeRef);
        }

        // Re-shorten branches/macros where they now fit.
        body.OptimizeBranches();
        // Offsets are recomputed by dnlib on write; keep the list tidy meanwhile.
        body.UpdateInstructionOffsets();
    }

    private static void InsertLoopGuard(
        Editor ed, CilBody body, Instruction edge, Local counter, IMethod loopStepRef)
    {
        var guard = new[]
        {
            Instruction.Create(OpCodes.Ldloc, counter),
            Instruction.Create(OpCodes.Ldc_I4_1),
            Instruction.Create(OpCodes.Conv_I8),
            Instruction.Create(OpCodes.Add),
            Instruction.Create(OpCodes.Dup),
            Instruction.Create(OpCodes.Stloc, counter),
            Instruction.Create(OpCodes.Call, loopStepRef),
        };
        foreach (var ni in guard) ed.InsertBefore(edge, ni);
        Redirect(body, edge, guard[0]);
    }

    private static void InsertMutationPoint(
        Editor ed, CilBody body, Instruction orig, List<DnMutant> here,
        ModuleDef module, IMethod hitRef, IField activeRef)
    {
        var done = Instruction.Create(OpCodes.Nop);

        var mutatedFirst = new Instruction[here.Count];
        var after = new List<Instruction> { Instruction.Create(OpCodes.Br, done) };
        for (int k = 0; k < here.Count; k++)
        {
            var arm = here[k].Build(orig, module).ToList();
            if (arm.Count == 0) arm.Add(Instruction.Create(OpCodes.Nop));
            mutatedFirst[k] = arm[0];
            after.AddRange(arm);
            after.Add(Instruction.Create(OpCodes.Br, done));
        }
        after.Add(done);

        var before = new List<Instruction>();
        foreach (var m in here)
        {
            before.Add(Instruction.Create(OpCodes.Ldc_I4, m.Id));
            before.Add(Instruction.Create(OpCodes.Call, hitRef));
        }
        for (int k = 0; k < here.Count; k++)
        {
            before.Add(Instruction.Create(OpCodes.Ldsfld, activeRef));
            before.Add(Instruction.Create(OpCodes.Ldc_I4, here[k].Id));
            before.Add(Instruction.Create(OpCodes.Beq, mutatedFirst[k]));
        }

        foreach (var ni in before) ed.InsertBefore(orig, ni);
        var anchor = orig;
        foreach (var ni in after) { ed.InsertAfter(anchor, ni); anchor = ni; }

        Redirect(body, orig, before[0]);
    }

    /// <summary>Repoint every branch operand and exception-handler boundary that
    /// referenced <paramref name="from"/> onto <paramref name="to"/>.</summary>
    private static void Redirect(CilBody body, Instruction from, Instruction to)
    {
        foreach (var ins in body.Instructions)
        {
            if (ReferenceEquals(ins, to)) continue;
            if (ReferenceEquals(ins.Operand, from)) ins.Operand = to;
            else if (ins.Operand is Instruction[] targets)
                for (int i = 0; i < targets.Length; i++)
                    if (ReferenceEquals(targets[i], from)) targets[i] = to;
        }
        foreach (var h in body.ExceptionHandlers)
        {
            if (ReferenceEquals(h.TryStart, from)) h.TryStart = to;
            if (ReferenceEquals(h.TryEnd, from)) h.TryEnd = to;
            if (ReferenceEquals(h.HandlerStart, from)) h.HandlerStart = to;
            if (ReferenceEquals(h.HandlerEnd, from)) h.HandlerEnd = to;
            if (ReferenceEquals(h.FilterStart, from)) h.FilterStart = to;
        }
    }

    /// <summary>Index-based stand-in for Cecil's <c>ILProcessor</c>. IndexOf uses
    /// reference identity (dnlib's Instruction has no value Equals), so it mirrors
    /// Cecil's object-identity insertion exactly.</summary>
    private sealed class Editor
    {
        private readonly IList<Instruction> _ins;
        public Editor(IList<Instruction> ins) => _ins = ins;
        public void InsertBefore(Instruction target, Instruction ni) => _ins.Insert(_ins.IndexOf(target), ni);
        public void InsertAfter(Instruction anchor, Instruction ni) => _ins.Insert(_ins.IndexOf(anchor) + 1, ni);
    }
}
