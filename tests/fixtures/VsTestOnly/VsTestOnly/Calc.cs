namespace VsTestOnly;

public static class Calc
{
    // One arithmetic mutant (a + b -> a - b) guarantees a non-empty catalog, so the run
    // reaches the host-selection gate rather than bailing early on "no mutants".
    public static int Add(int a, int b) => a + b;
}
