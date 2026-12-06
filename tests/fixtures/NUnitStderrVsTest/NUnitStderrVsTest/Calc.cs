namespace NUnitStderrVsTest;

// Forced verdicts for NUnit 3.13 on the VSTest host whose tests write to stderr (#819).
public static class Calc
{
    // KILLED warm: Adds pins a + b (-> a - b).
    public static int Add(int a, int b) => a + b;

    // SURVIVES warm, covered: pinned only at 0, where n + n == n - n.
    public static int Twice(int n) => n + n;
}
