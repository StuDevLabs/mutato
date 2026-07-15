namespace NUnitMtp;

// Forced verdicts for the NUnit-on-MTP-2.0 flavour of the VSTest host (arithmetic mutates
// `+` -> `-`). The warm kill is the one that mattered for #83: a failing NUnit test under the
// EnableNUnitRunner / adapter-6.x runner must produce a fast in-process kill, not a hang.
public static class Calc
{
    // .cctor mutant (10 + 5 -> 10 - 5), KILLED cold via the VSTest one-shot worker.
    public static readonly int Threshold = 10 + 5;

    // KILLED warm: Adds and both TestCase rows pin a + b (the failing-test path).
    public static int Add(int a, int b) => a + b;

    // SURVIVES warm, covered: pinned only at 0, where n + n == n - n.
    public static int Twice(int n) => n + n;
}
