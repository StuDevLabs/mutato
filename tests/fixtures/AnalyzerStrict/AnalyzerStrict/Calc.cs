namespace AnalyzerStrict;

// Ordinary mutatable code — the point of this fixture is not the target but the TEST
// project's build strictness (see the fixture's .editorconfig). Kept trivial so a
// green baseline only needs the two suites below to pass.
public static class Calc
{
    public static int Add(int a, int b)
    {
        return a + b;
    }

    public static bool IsPositive(int n)
    {
        return n > 0;
    }
}
