namespace Lib;

// The one target of a run with two suites, recompiled by each suite's build.
public static class Calc
{
    public static bool IsPositive(int x) => x > 0;

    public static int Add(int a, int b) => a + b;
}
