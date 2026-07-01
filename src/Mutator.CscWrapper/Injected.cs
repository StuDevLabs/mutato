// The runtime source injected into the target compilation, making the produced
// assembly self-contained and directly flippable. Mirrors src/Mutator.Runtime's
// MutantContext surface (ActiveId / Recording / coverage) so the existing runner
// model applies unchanged; production would /reference Mutator.Runtime instead.
static class Injected
{
    public const string Source = """
    namespace Mutator
    {
        public static class MutantContext
        {
            public static int ActiveId;
            public static bool Recording;
            static MutantContext()
            {
                if (int.TryParse(System.Environment.GetEnvironmentVariable("MUTANT_ACTIVE_ID"), out var id))
                    ActiveId = id;
            }
            private static readonly object _gate = new object();
            private static readonly System.Collections.Generic.HashSet<int> _covered = new System.Collections.Generic.HashSet<int>();

            // Called from every mutation point: records coverage for the group and
            // returns the active mutant id the ternary chain selects on.
            public static int Sel(int groupId)
            {
                if (Recording) { lock (_gate) _covered.Add(groupId); }
                return ActiveId;
            }
            public static int[] Covered() { lock (_gate) { var a = new int[_covered.Count]; _covered.CopyTo(a); return a; } }
            public static void ClearCoverage() { lock (_gate) _covered.Clear(); }

            // ---- Loop guard --------------------------------------------------
            // The rewriter injects a per-call iteration counter into every loop it
            // guards and calls LoopStep with it. A mutant that turns a loop infinite
            // trips the budget and throws, so the test fails (mutant killed) without
            // hanging the host until the orchestrator's timeout fires.
            public static long LoopBudget = 1_000_000;
            public static void LoopStep(long counter)
            {
                if (counter > LoopBudget) throw new MutationLoopException();
            }

            // ---- Recursion guard --------------------------------------------
            // Injected at every guarded method's entry. A mutant that breaks a
            // recursion base case would overflow the stack (UNCATCHABLE, kills the
            // warm host); EnsureSufficientExecutionStack throws a CATCHABLE exception
            // just before the real overflow instead -> test fails = mutant killed,
            // host survives. Stateless, so nothing to reset on unwinding.
            public static void GuardStack() =>
                System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        }

        public sealed class MutationLoopException : System.Exception
        {
            public MutationLoopException() : base("Mutation exceeded loop iteration budget (likely an infinite loop).") { }
        }
    }
    """;
}
