namespace NUnitNative;

// Forced verdicts for the in-process NUnit host (#663), on NUnit 5 with no VSTest adapter at all
// (arithmetic mutates `+` -> `-`).
public static class Calc
{
    // .cctor mutant (10 + 5 -> 10 - 5), KILLED cold by the NUnit host's own one-shot.
    public static readonly int Threshold = 10 + 5;

    // KILLED warm: Adds, the rows and the tail all pin a + b.
    public static int Add(int a, int b) => a + b;

    // SURVIVES warm, covered: pinned only at 0, where n + n == n - n.
    public static int Twice(int n) => n + n;

    // KILLED warm (n * 3 -> n / 3), and only by the [Random] rows: their names carry the random values, so the
    // coverage worker and the warm worker must draw the same ones to agree on which tests cover it.
    public static int Triple(int n) => n * 3;
}
