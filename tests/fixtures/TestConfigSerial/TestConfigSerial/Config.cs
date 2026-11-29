namespace TestConfigSerial;

// Initialized in the .cctor, so both mutants run COLD: a one-shot replay of the WHOLE suite, gate tests included,
// with the mutant active. A cold host that runs collections in parallel fails the gate and kills the survivor too.
public static class Config
{
    // Killed: ConfigTests pins it.
    public static readonly int Threshold = 10 + 5;

    // Survived: read by a test, asserted by none.
    public static readonly int Seed = 2 + 3;
}

// Mutants the warm host scores.
public static class Calc
{
    public static int Add(int a, int b) => a + b;
}
