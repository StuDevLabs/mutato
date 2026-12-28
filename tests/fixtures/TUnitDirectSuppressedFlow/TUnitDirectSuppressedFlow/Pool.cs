namespace TUnitDirectSuppressedFlow;

/// <summary>Reached only from pool threads the test's async flow doesn't reach, as in Kevlar's
/// ExecutionContext.SuppressFlow tests.</summary>
public static class Pool
{
    // Pinned by its test: a kill. '+' -> '-'.
    public static int Pinned(int x) => x + 1;

    // Run off the flow by one test, and pinned by another on its own: a kill like any other. '-' -> '+'.
    public static int Shared(int x) => x - 7;

    // Nothing checks the value: an honest survivor. '*' -> '/'.
    public static int Unpinned(int x) => x * 2;
}
