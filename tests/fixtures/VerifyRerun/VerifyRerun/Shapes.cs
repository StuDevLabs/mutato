namespace VerifyRerun;

/// <summary>Known verdicts under the snapshot tests, which only ever pass 50, 5 and "World": the
/// three `&gt;` → `&gt;=` boundary mutants are equivalent for those inputs (TRUE verdict: Survived),
/// every other covered mutant changes the snapshot (Killed). A warm lane that fails Verify's second
/// run of a test in-process kills the equivalents too — which is what this fixture exists to catch.</summary>
public static class Shapes
{
    public static string Describe(int n) => n > 100 ? "huge" : n > 10 ? "big" : "small";

    public static int Clamp(int x) => x > 100 ? 100 : x;

    public static string Greet(string name) => "Hello, " + name;
}
