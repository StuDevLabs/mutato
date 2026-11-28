namespace TwoTfmTarget;

// The two compiles of this file agree from Grow on, but not before it: the net10.0 build (the one the tests
// load) has Tenfold, the net8.0 build has Eightfold and Twice. A catalog from the net8.0 compile puts the
// verdicts of the tested build on lines that build doesn't have (#605: Parlot's netstandard2.0 source
// generator, NodaTime.Testing).
public static class Calc
{
#if NET10_0_OR_GREATER
    public static int Tenfold(int n) => n * 10;
#else
    public static int Eightfold(int n) => n * 8;

    public static int Twice(int n) => n * 2;
#endif

    public static int Grow(int n) => n + 1;
}
