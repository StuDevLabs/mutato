namespace TpaCompile;

// The library a generator/analyzer-style suite compiles snippets against (#766).
public static class Greeter
{
    // A .cctor mutant, so it runs COLD: a one-shot of the covering class in a fresh worker. GreeterTests only checks
    // Seed is non-zero, so `2 - 3` survives, unless the cold run's TPA lacks this assembly and the compile test,
    // which runs in the same class-scoped one-shot, fails and scores it Killed.
    public static readonly int Seed = 2 + 3;

    // Killed: GreeterTests pins Add.
    public static int Add(int a, int b) => a + b;
}
