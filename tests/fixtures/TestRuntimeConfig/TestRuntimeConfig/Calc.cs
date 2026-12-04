namespace TestRuntimeConfig;

// Ordinary mutatable logic so the run reaches verdicts: one pinned (killed), one loosely covered (survives). The point of
// the fixture is the runtime-settings guard in the test project.
public static class Calc
{
    public static int Add(int a, int b) => a + b;

    public static int Scale(int n) => n * 2;
}
