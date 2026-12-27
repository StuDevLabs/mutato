namespace TestExclusions;

public static class Calc
{
    // Decided by a process of its own: killed by the one kept test that reads it.
    public static readonly int Seed = 10 + 5;

    public static int Add(int a, int b) => a + b;

    // Every kept test reaches it with 0, so "n - n" survives unless a left-out test runs.
    public static int Twice(int n) => n + n;
}

// No kept test reaches it: a cold run that ran a left-out test would fail, and kill it.
public static class Untouched
{
    public static readonly int Seed = 2 + 3;
}
