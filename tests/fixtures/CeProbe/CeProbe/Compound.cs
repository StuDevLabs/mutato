namespace CeProbe;

// Compound-assignment swap is NOT type-gated (CompoundSwap has no semantic-model
// check). On a string operand the swap `+=` -> `-=` is CS0019 (operator '-' cannot
// be applied to string). On a numeric operand the same swap is valid.
public static class Compound
{
    public static string BuildString(string seed)
    {
        var s = seed;
        s += "x";        // mutant: s -= "x"  => CS0019 (string has no operator -)
        s += "y";        // mutant: s -= "y"  => CS0019
        return s;
    }

    public static int Accumulate(int seed)
    {
        var n = seed;
        n += 3;          // mutant: n -= 3  => valid (numeric)
        n *= 2;          // mutant: n /= 2  => valid (numeric)
        return n;
    }

    public static System.DateTime Advance(System.DateTime start, System.TimeSpan step)
    {
        var t = start;
        t += step;       // mutant: t -= step => valid (DateTime - TimeSpan exists)
        return t;
    }
}
