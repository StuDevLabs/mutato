namespace MixedAdapterVsTest;

// Forced verdicts for a suite with two VSTest adapters beside it (#851) (arithmetic mutates `+` -> `-`).
public static class Calc
{
    // KILLED warm, by the NUnit test only: its case must reach the NUnit executor.
    public static int Add(int a, int b) => a + b;

    // KILLED warm, by the MSTest test only: its case must reach the MSTest executor.
    public static int Twice(int n) => n + n;
}
