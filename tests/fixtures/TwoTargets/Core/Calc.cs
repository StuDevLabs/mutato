namespace Core;

// One of the two targets of a run with several (ADR 0002). The tests reach it only through Extras.
public static class Calc
{
    // Pinned by the tests: every mutant here dies.
    public static int Add(int a, int b) => a + b;

    // Called only with a zero operand, so * and / agree: a survivor.
    public static int Scale(int a, int b) => a * b;
}
