namespace MsTestClassic;

// Forced verdicts for the classic-MSTest flavour of the VSTest host (arithmetic mutates `+` -> `-`).
public static class Calc
{
    // .cctor mutant (10 + 5 -> 10 - 5), KILLED cold via the VSTest one-shot worker.
    public static readonly int Threshold = 10 + 5;

    // KILLED warm: Adds and both DataRow rows pin a + b.
    public static int Add(int a, int b) => a + b;

    // SURVIVES warm, covered: pinned only at 0, where n + n == n - n.
    public static int Twice(int n) => n + n;
}
