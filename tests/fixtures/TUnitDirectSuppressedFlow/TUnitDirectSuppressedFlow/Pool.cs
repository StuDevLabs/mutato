namespace TUnitDirectSuppressedFlow;

/// <summary>Reached only from pool threads the test's async flow doesn't reach, as in Kevlar's
/// ExecutionContext.SuppressFlow tests.</summary>
public static class Pool
{
    // Pinned by its test: a kill. '+' -> '-'.
    public static int Pinned(int x) => x + 1;

    // Nothing checks the value: an honest survivor. '*' -> '/'.
    public static int Unpinned(int x) => x * 2;
}
