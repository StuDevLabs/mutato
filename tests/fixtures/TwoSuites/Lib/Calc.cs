namespace Lib;

// The one target of a run with two suites (ADR 0002). Each member is tested a different way by each suite.
public static class Calc
{
    // Lib.Tests calls it only with a zero operand, where * and / agree: a survivor there, which Lib.Integration.Tests
    // kills.
    public static int Scale(int a, int b) => a * b;

    // Both suites call it only with zero, where / and * agree: a survivor of each, decided by both.
    public static int Half(int x) => x / 2;

    // Only Lib.Integration.Tests reaches it, and never at the boundary: a survivor one suite alone covers.
    public static bool IsPositive(int x) => x > 0;
}
