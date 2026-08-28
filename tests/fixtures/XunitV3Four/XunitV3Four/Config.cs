// XunitV3Four = ColdCctor on xunit.v3 4.0.0 (#363). mutato's in-process xUnit host is built
// against the 3.x line; a suite one major up loads a second xunit.v3.core beside it and the
// host discovers nothing. Auto-selection must route this suite to the MTP host and score it
// EXACTLY as ColdCctor scores: Threshold Killed, Untouched Survived, scoped by -class.
namespace XunitV3Four;

// .cctor mutants run COLD: a fresh `dotnet exec tests.dll` per mutant, scoped by the
// runner's NATIVE class filter (xUnit v3 takes `-class`; `--filter-class` is rejected
// and the non-zero exit scores every cold mutant Killed spuriously — the ColdFilterArgs
// incident on Brighter).
public static class Config
{
    // Killed: ConfigTests pins Threshold's value through Clamp.
    public static readonly int Threshold = 10 + 5;

    public static int Clamp(int x) => x > Threshold ? Threshold : x;
}

// Survivor: the scoped run (--test-class ConfigTests) never touches this type, so its
// initializer never even executes — the cold process must exit 0 and the mutant must
// be reported Survived. A wrong filter flag (or an unfiltered run hitting the failing
// OtherTests) turns it Killed, which is exactly the drift this fixture pins.
public static class Untouched
{
    public static readonly int Seed = 2 + 3;
}
