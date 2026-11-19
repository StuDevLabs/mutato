namespace TUnitColdProbe;

// One type with both kinds of mutant. Its field initializers run in the static constructor, so their mutants go
// cold; Scaled's run warm. Nothing reads Base directly: the tests that pin it do so through Scaled, so the tests
// that cover the type's member are the ones that kill the cold mutant, and the cold probe finds them without
// running the whole suite. Nothing pins Seed, so its mutant survives, and the probe has to leave it to the suite.
public static class Rates
{
    public static readonly int Base = 10 + 5;

    public static readonly int Seed = 2 + 3;

    public static int Scaled(int x) => x * Base;
}
