namespace Core;

// A target both suites reach (ADR 0002): Core.Tests directly, All.Tests through Extras.
public static class Calc
{
    // Pinned by Core.Tests: every mutant here dies in the first suite.
    public static int Add(int a, int b) => a + b;

    // Core.Tests calls it only with a zero operand, where * and / agree: a survivor there, which All.Tests kills.
    public static int Scale(int a, int b) => a * b;
}
