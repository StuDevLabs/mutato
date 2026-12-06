namespace NUnit313VsTest;

// Forced verdicts for NUnit before 3.14, auto-selected onto the VSTest host (#819) (arithmetic mutates `+` -> `-`).
public static class Calc
{
    // .cctor mutant (10 + 5 -> 10 - 5), KILLED cold via the VSTest one-shot worker.
    public static readonly int Threshold = 10 + 5;

    // KILLED warm: Adds and both TestCase rows pin a + b.
    public static int Add(int a, int b) => a + b;

    // SURVIVES warm, covered: pinned only at 0, where n + n == n - n.
    public static int Twice(int n) => n + n;

    // KILLED warm (n * 3 -> n / 3), but only by Triples — the one test that reaches it. Coverage
    // credited to any other test runs a test that never calls Triple, and scores it Survived.
    public static int Triple(int n) => n * 3;

    // SURVIVES warm (#606): covered by a test that passes without killing it and by two that run it and then
    // end Ignored and Inconclusive, in the baseline too. Neither can pass, but both ran, so it's no under-run.
    public static int Offset(int n) => n + 7;
}
