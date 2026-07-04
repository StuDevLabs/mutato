namespace OutVarCall;

// Pins the out-var scope break: `M(out var x);` as a statement must get NO removal
// mutant — the StmtGuard block would shrink x's scope and break every later use
// (CS0103 far from the schema; before the fix, the unattributable error reverted the
// whole file and silently dropped every other mutant in it).
public static class Outs
{
    private static void Seed(out int v) => v = 41;

    public static int Bump()
    {
        Seed(out var x);
        return x + 1;
    }

    public static int Twice()
    {
        Seed(out var y);
        y += 1;
        return y * 2;
    }
}
