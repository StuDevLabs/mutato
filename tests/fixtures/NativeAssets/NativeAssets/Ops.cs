namespace NativeAssets;

// One mutable method, so the run has a mutant to decide once the baseline is green.
public static class Ops
{
    public static long Add(long a, long b) => a + b;
}
