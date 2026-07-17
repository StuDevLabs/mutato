namespace PinnedRefTf;

// Plain arithmetic/comparison that compiles identically under netstandard2.0 and net10.0 —
// the point of the fixture is the TFM RESOLUTION, not the mutations, so keep the surface
// framework-agnostic and give it a couple of obvious mutants to prove a catalog was produced.
public static class Calc
{
    public static int Grow(int n) => n + 1;             // Arithmetic mutant

    public static bool AtLeast(int value, int min) => value >= min;   // Comparison mutant
}
