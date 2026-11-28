using System.Runtime.CompilerServices;

namespace OwnStackGuard;

// A recursive visitor that guards its own depth, as NCalc's do (#644): a deep input fails with a catchable
// InsufficientExecutionStackException instead of overflowing the stack.
public static class Nesting
{
    public static int Depth(int n)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return n == 0 ? 0 : Depth(n - 1) + 1;
    }
}
