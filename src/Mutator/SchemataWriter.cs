using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace Mutator;

/// <summary>
/// The schemata weaver. Instead of detouring a live method at runtime (the old
/// Harmony transpiler), it splices the schemata weave into the method body on
/// disk with Mono.Cecil. For every mutation point it emits coverage
/// <c>Hit</c> calls + an <c>if (ActiveId == id) goto mutated</c> dispatch chain;
/// at every loop back-edge it injects the loop guard. The output is a normal
/// assembly that, loaded once, flips mutants by writing
/// <see cref="MutantContext.ActiveId"/> — no live patching at all.
///
/// The bookkeeping Harmony hid from us and we now do by hand:
///   * SimplifyMacros/OptimizeMacros so inserted IL can't overflow short branches,
///   * redirecting incoming branch + exception-handler boundaries onto the first
///     inserted instruction when we splice in front of a target.
/// </summary>
public static class SchemataWriter
{
    public static void Weave(ModuleDefinition module, IReadOnlyList<CecilMutant> mutants)
    {
        var hitRef = module.ImportReference(typeof(MutantContext).GetMethod(nameof(MutantContext.Hit)));
        var loopStepRef = module.ImportReference(typeof(MutantContext).GetMethod(nameof(MutantContext.LoopStep)));
        var guardStackRef = module.ImportReference(typeof(MutantContext).GetMethod(nameof(MutantContext.GuardStack)));
        var activeRef = module.ImportReference(typeof(MutantContext).GetField(nameof(MutantContext.ActiveId)));

        foreach (var group in mutants.GroupBy(m => m.Method))
            WeaveMethod(group.Key, group.ToList(), module, hitRef, loopStepRef, guardStackRef, activeRef);
    }

    private static void WeaveMethod(
        MethodDefinition method, List<CecilMutant> mutants, ModuleDefinition module,
        MethodReference hitRef, MethodReference loopStepRef, MethodReference guardStackRef, FieldReference activeRef)
    {
        var body = method.Body;

        // Long-form everything so our inserts can't overflow a short branch.
        // (We matched operators on the macro forms already, during the scan.)
        body.SimplifyMacros();

        var il = body.GetILProcessor();

        // Snapshot the original instruction stream + an index map for back-edge
        // detection. Object references stay valid across insertion.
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

        var first = original[0];

        // Recursion guard: a catchable stack check at method ENTRY. A mutant that
        // breaks a recursion base case would StackOverflow (uncatchable, kills the
        // host); GuardStack throws a catchable exception first -> mutant killed,
        // host survives. Method entry is positional, so inserting before the first
        // instruction runs it once per call (not per loop iteration) — no redirect.
        if (Environment.GetEnvironmentVariable("MUTATE_NO_RECURSION_GUARD") != "1")
            il.InsertBefore(first, Instruction.Create(OpCodes.Call, guardStackRef));

        // Loop-guard counter local, initialised to 0 at method entry.
        VariableDefinition? counter = null;
        if (backEdges.Count > 0)
        {
            counter = new VariableDefinition(module.TypeSystem.Int64);
            body.Variables.Add(counter);
            il.InsertBefore(first, Instruction.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, Instruction.Create(OpCodes.Conv_I8));
            il.InsertBefore(first, Instruction.Create(OpCodes.Stloc, counter));
        }

        var byTarget = mutants.GroupBy(m => m.Target).ToDictionary(g => g.Key, g => g.ToList());

        // Single pass over the snapshot: guard first (so it sits before any
        // dispatch on the same instruction — the counter always advances),
        // then the mutation weave.
        foreach (var orig in original)
        {
            if (counter is not null && backEdges.Contains(orig))
                InsertLoopGuard(il, body, orig, counter, loopStepRef);

            if (byTarget.TryGetValue(orig, out var here))
                InsertMutationPoint(il, body, orig, here, hitRef, activeRef);
        }

        body.OptimizeMacros();
    }

    private static void InsertLoopGuard(
        ILProcessor il, MethodBody body, Instruction edge, VariableDefinition counter, MethodReference loopStepRef)
    {
        // counter++; LoopStep(counter);  (net stack effect 0, branch operands preserved)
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
        foreach (var ni in guard) il.InsertBefore(edge, ni);
        // Anything that jumped to the back-edge branch must now run the guard first.
        Redirect(body, edge, guard[0]);
    }

    private static void InsertMutationPoint(
        ILProcessor il, MethodBody body, Instruction orig, List<CecilMutant> here,
        MethodReference hitRef, FieldReference activeRef)
    {
        var done = Instruction.Create(OpCodes.Nop);

        // ---- after the original arm: br done; then each mutated arm; then done.
        var mutatedFirst = new Instruction[here.Count];
        var after = new List<Instruction> { Instruction.Create(OpCodes.Br, done) };
        for (int k = 0; k < here.Count; k++)
        {
            var arm = here[k].Build(orig, body.Method.Module).ToList();
            if (arm.Count == 0) arm.Add(Instruction.Create(OpCodes.Nop)); // e.g. statement removal of a 0-arg call
            mutatedFirst[k] = arm[0];
            after.AddRange(arm);
            after.Add(Instruction.Create(OpCodes.Br, done));
        }
        after.Add(done);

        // ---- before the original arm: coverage Hit calls, then the dispatch.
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
        // Fall-through from the dispatch lands positionally on `orig` (original arm).

        foreach (var ni in before) il.InsertBefore(orig, ni);
        var anchor = orig;
        foreach (var ni in after) { il.InsertAfter(anchor, ni); anchor = ni; }

        // Incoming branches / handler boundaries that targeted `orig` now enter
        // at the coverage+dispatch block. The dispatch's own beqs point at the
        // mutated arms (not orig), so they're untouched.
        Redirect(body, orig, before[0]);
    }

    /// <summary>Repoint every branch operand and exception-handler boundary that
    /// referenced <paramref name="from"/> onto <paramref name="to"/>.</summary>
    private static void Redirect(MethodBody body, Instruction from, Instruction to)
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
}
