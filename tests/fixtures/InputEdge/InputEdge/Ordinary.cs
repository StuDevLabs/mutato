namespace InputEdge;

// A plain, ordinarily-mutable sibling of Edges.cs. Its mutants MUST survive a rewrite fault
// injected into Edges.cs — that is the whole point of the per-file boundary (#101 / G-101):
// one bad file becomes one unmutated file, not an aborted, report-less run.
public static class Ordinary
{
    public static int Add(int a, int b) => a + b;          // Arithmetic: a + b -> a - b

    public static bool IsPositive(int n) => n > 0;         // Comparison: n > 0 -> n >= 0 / n < 0
}
