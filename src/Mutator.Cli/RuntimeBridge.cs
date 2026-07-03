using System.Reflection;

namespace Mutator.Cli;

/// <summary>
/// Reflection handle onto the <c>Mutator.MutantContext</c>(s) the mutation run talks to.
/// Because the runtime is compiled INTO the target (not shared as a referenced dll), the
/// host can't bind to that type at compile time — it reaches the target's copy through
/// this bridge instead.
///
/// There can be MORE THAN ONE copy. The mutated target always carries its own injected
/// MutantContext (the primary). If the test project also references the opt-in
/// DotNetMutate.Testing hooks, those were compiled against a real Mutator.Runtime.dll and
/// bind to ITS MutantContext — a second, distinct copy. To keep them acting as one, the
/// bridge fans every write (active mutant, recording flag, armed deadline/ceiling) across
/// ALL copies and MERGES reads (coverage, budget baseline) back from them. So the mutated
/// code and a test-side GuardedFakeTimeProvider share one logical runtime even though the
/// type is duplicated — the property the single shared Mutator.Runtime.dll used to give
/// for free.
///
/// This costs nothing on the hot path: the mutation points (Sel/Hit) and woven guards run
/// entirely inside the target and read its OWN statics directly. The host only touches the
/// bridge at run boundaries — flip the active mutant, arm a deadline, read coverage back —
/// i.e. O(mutants), never O(hits). The values it hands back and sets (int, HashSet, the
/// delegate and AsyncLocal) are corlib types shared across the assembly-identity boundary,
/// so they cast cleanly; only MutantContext itself is duplicated.
/// </summary>
internal sealed class RuntimeBridge
{
    // One reflected view of a single MutantContext copy.
    private sealed class Handle
    {
        internal readonly FieldInfo ActiveId, Recording, HostActive, BudgetCeiling, Resolver;
        internal readonly AsyncLocal<string?> CurrentTest;
        internal readonly MethodInfo ClearCoverage, CoverageGet, BudgetBaseline, ArmDeadline, DisarmDeadline;

        internal Handle(Type mc)
        {
            const BindingFlags PS = BindingFlags.Public | BindingFlags.Static;
            FieldInfo F(string n) => mc.GetField(n, PS) ?? throw new MissingFieldException(mc.FullName, n);
            MethodInfo M(string n, params Type[] a) => mc.GetMethod(n, PS, a) ?? throw new MissingMethodException(mc.FullName, n);

            ActiveId = F(nameof(MutantContext.ActiveId));
            Recording = F(nameof(MutantContext.Recording));
            HostActive = F(nameof(MutantContext.HostActive));
            BudgetCeiling = F(nameof(MutantContext.BudgetCeiling));
            Resolver = F(nameof(MutantContext.CurrentTestResolver));
            CurrentTest = (AsyncLocal<string?>)F(nameof(MutantContext.CurrentTest)).GetValue(null)!;
            ClearCoverage = M(nameof(MutantContext.ClearCoverage));
            CoverageGet = mc.GetProperty(nameof(MutantContext.Coverage), PS)?.GetGetMethod()
                ?? throw new MissingMemberException(mc.FullName, nameof(MutantContext.Coverage));
            BudgetBaseline = M(nameof(MutantContext.BudgetBaseline));
            ArmDeadline = M(nameof(MutantContext.ArmDeadline), typeof(int));
            DisarmDeadline = M(nameof(MutantContext.DisarmDeadline));
        }
    }

    private readonly List<Handle> _handles = new();

    private RuntimeBridge(Type primary) => _handles.Add(new Handle(primary));

    /// <summary>Bind to the injected runtime in an instrumented target assembly.</summary>
    public static RuntimeBridge Bind(Assembly target)
    {
        var mc = target.GetType("Mutator.MutantContext")
            ?? throw new InvalidOperationException(
                $"instrumented target '{target.GetName().Name}' has no Mutator.MutantContext — was it built through csc-mut?");
        return new RuntimeBridge(mc);
    }

    /// <summary>
    /// Attach an additional MutantContext copy (e.g. the one a referenced Mutator.Runtime.dll
    /// carries for the opt-in test hooks) so it moves in lockstep with the target's injected
    /// copy. No-op if the assembly has no MutantContext or it is already attached.
    /// </summary>
    public void AttachPeer(Assembly peer)
    {
        var mc = peer.GetType("Mutator.MutantContext");
        if (mc is null) return;
        if (_handles.Any(h => h.ActiveId.DeclaringType == mc)) return;
        _handles.Add(new Handle(mc));
    }

    public int ActiveId { set { foreach (var h in _handles) h.ActiveId.SetValue(null, value); } }
    public bool Recording { set { foreach (var h in _handles) h.Recording.SetValue(null, value); } }
    public bool HostActive { set { foreach (var h in _handles) h.HostActive.SetValue(null, value); } }
    public double BudgetCeiling { set { foreach (var h in _handles) h.BudgetCeiling.SetValue(null, value); } }
    public Func<string?>? CurrentTestResolver { set { foreach (var h in _handles) h.Resolver.SetValue(null, value); } }
    public string? CurrentTest { set { foreach (var h in _handles) h.CurrentTest.Value = value; } }

    public void ClearCoverage() { foreach (var h in _handles) h.ClearCoverage.Invoke(null, null); }
    public void ArmDeadline(int budgetMs) { foreach (var h in _handles) h.ArmDeadline.Invoke(null, [budgetMs]); }
    public void DisarmDeadline() { foreach (var h in _handles) h.DisarmDeadline.Invoke(null, null); }

    /// <summary>Union of coverage across every copy (mutated code records into the target's
    /// copy; a peer stays empty — but merging keeps this correct if that ever changes).</summary>
    public IReadOnlyDictionary<int, HashSet<string>> Coverage
    {
        get
        {
            if (_handles.Count == 1)
                return (IReadOnlyDictionary<int, HashSet<string>>)_handles[0].CoverageGet.Invoke(null, null)!;
            var merged = new Dictionary<int, HashSet<string>>();
            foreach (var h in _handles)
                foreach (var (mid, uids) in (IReadOnlyDictionary<int, HashSet<string>>)h.CoverageGet.Invoke(null, null)!)
                    (merged.TryGetValue(mid, out var s) ? s : merged[mid] = new()).UnionWith(uids);
            return merged;
        }
    }

    /// <summary>Per-test max magnitude, merged across copies by max — the test-side hooks
    /// report into the peer copy, so this is where a GuardedFakeTimeProvider's baseline
    /// surfaces.</summary>
    public IReadOnlyDictionary<string, double> BudgetBaseline()
    {
        if (_handles.Count == 1)
            return (IReadOnlyDictionary<string, double>)_handles[0].BudgetBaseline.Invoke(null, null)!;
        var merged = new Dictionary<string, double>();
        foreach (var h in _handles)
            foreach (var (uid, v) in (IReadOnlyDictionary<string, double>)h.BudgetBaseline.Invoke(null, null)!)
                if (!merged.TryGetValue(uid, out var cur) || v > cur) merged[uid] = v;
        return merged;
    }
}
