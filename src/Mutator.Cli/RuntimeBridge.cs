using System.Reflection;

namespace Mutator.Cli;

/// <summary>
/// Reflection handle onto the <c>Mutator.MutantContext</c> the source-rewrite injects INTO
/// the target assembly. Because the runtime is compiled into the target (not shared as a
/// referenced dll), the host can't bind to that type at compile time — it reaches the
/// target's copy through this bridge instead.
///
/// There is exactly ONE copy. The target carries the injected MutantContext, and every
/// other party resolves to it: the warm worker's AssemblyResolve and the cold subprocess's
/// startup hook both redirect the opt-in hooks' <c>Mutator.Runtime</c> reference onto this
/// same assembly (the peer Mutator.Runtime.dll is removed). So a test-side
/// GuardedFakeTimeProvider and the mutated code share one runtime — no second copy to
/// mirror or merge.
///
/// This costs nothing on the hot path: the mutation points (Sel/Hit) and woven guards run
/// entirely inside the target and read its OWN statics directly. The host only touches the
/// bridge at run boundaries — flip the active mutant, arm a deadline, read coverage back —
/// i.e. O(mutants), never O(hits). The values it hands back and sets (int, HashSet, the
/// delegate and AsyncLocal) are corlib types shared across the assembly-identity boundary,
/// so they cast cleanly; only MutantContext itself lives in the target.
/// </summary>
internal sealed class RuntimeBridge
{
    private readonly FieldInfo _activeId, _recording, _hostActive, _budgetCeiling, _resolver;
    private readonly AsyncLocal<string?> _currentTest;
    private readonly MethodInfo _clearCoverage, _coverageGet, _budgetBaseline, _armDeadline, _disarmDeadline;

    private RuntimeBridge(Type mc)
    {
        const BindingFlags PS = BindingFlags.Public | BindingFlags.Static;
        FieldInfo F(string n) => mc.GetField(n, PS) ?? throw new MissingFieldException(mc.FullName, n);
        MethodInfo M(string n, params Type[] a) => mc.GetMethod(n, PS, a) ?? throw new MissingMethodException(mc.FullName, n);

        _activeId = F(nameof(MutantContext.ActiveId));
        _recording = F(nameof(MutantContext.Recording));
        _hostActive = F(nameof(MutantContext.HostActive));
        _budgetCeiling = F(nameof(MutantContext.BudgetCeiling));
        _resolver = F(nameof(MutantContext.CurrentTestResolver));
        _currentTest = (AsyncLocal<string?>)F(nameof(MutantContext.CurrentTest)).GetValue(null)!;
        _clearCoverage = M(nameof(MutantContext.ClearCoverage));
        _coverageGet = mc.GetProperty(nameof(MutantContext.Coverage), PS)?.GetGetMethod()
            ?? throw new MissingMemberException(mc.FullName, nameof(MutantContext.Coverage));
        _budgetBaseline = M(nameof(MutantContext.BudgetBaseline));
        _armDeadline = M(nameof(MutantContext.ArmDeadline), typeof(int));
        _disarmDeadline = M(nameof(MutantContext.DisarmDeadline));
    }

    /// <summary>Bind to the injected runtime in an instrumented target assembly.</summary>
    public static RuntimeBridge Bind(Assembly target)
    {
        var mc = target.GetType("Mutator.MutantContext")
            ?? throw new InvalidOperationException(
                $"instrumented target '{target.GetName().Name}' has no Mutator.MutantContext — was it built through csc-mut?");
        return new RuntimeBridge(mc);
    }

    public int ActiveId { set => _activeId.SetValue(null, value); }
    public bool Recording { set => _recording.SetValue(null, value); }
    public bool HostActive { set => _hostActive.SetValue(null, value); }
    public double BudgetCeiling { set => _budgetCeiling.SetValue(null, value); }
    public Func<string?>? CurrentTestResolver { set => _resolver.SetValue(null, value); }
    public string? CurrentTest { set => _currentTest.Value = value; }

    public void ClearCoverage() => _clearCoverage.Invoke(null, null);
    public IReadOnlyDictionary<int, HashSet<string>> Coverage =>
        (IReadOnlyDictionary<int, HashSet<string>>)_coverageGet.Invoke(null, null)!;
    public IReadOnlyDictionary<string, double> BudgetBaseline() =>
        (IReadOnlyDictionary<string, double>)_budgetBaseline.Invoke(null, null)!;
    public void ArmDeadline(int budgetMs) => _armDeadline.Invoke(null, [budgetMs]);
    public void DisarmDeadline() => _disarmDeadline.Invoke(null, null);
}
