namespace CompoundSwapGate;

// Pins the compound-assignment swap type-gate (#96 / #106). The swap (`+=`->`-=`, …) is
// syntax-only, so it must only be emitted where the SWAPPED operator actually compiles:
//   - numeric operand: `n += 1` -> `n -= 1;` is valid  -> MUST still be offered;
//   - string operand:  `s += "x"` -> `s -= "x"` is CS0019 -> MUST NOT be offered;
//   - a type with `operator +` but no `operator -`: `acc += 5` -> `acc -= 5` is CS0019
//     -> MUST NOT be offered.
// With the backstop off (as this fixture runs), a pre-gate regression re-emits those two
// CE mutants and the instrumented build fails outright — so the guard is revert-verified.
public readonly struct Accumulator
{
    public int Total { get; }
    public Accumulator(int total) => Total = total;

    // operator + only, deliberately no operator - : `acc -= n` does not compile.
    public static Accumulator operator +(Accumulator a, int n) => new(a.Total + n);
}

public static class Ops
{
    public static int Numeric(int seed)
    {
        var n = seed;
        n += 1;             // numeric -> swap `n -= 1;` is valid -> offered
        return n;
    }

    public static string Concat(string seed)
    {
        var s = seed;
        s += "x";           // string concat -> swap `s -= "x"` is CS0019 -> suppressed
        return s;
    }

    public static int Custom(int seed)
    {
        var acc = new Accumulator(seed);
        acc += 5;           // no operator - -> swap `acc -= 5` is CS0019 -> suppressed
        return acc.Total;
    }
}
