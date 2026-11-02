// XunitV3Four = ColdCctor on xunit.v3 4.x (#363, #482). Mutato's own xUnit pin is on the 3.x line;
// a host on that copy would load a second xunit.v3.core and discover nothing. Auto-selection must
// run this suite on the in-process driver and score it EXACTLY as ColdCctor scores, as must
// --host mtp: Threshold Killed, Untouched Survived, scoped to one class.
namespace XunitV3Four;

// .cctor mutants run COLD. Under --host mtp that is a fresh `dotnet exec tests.dll` per mutant,
// scoped by the runner's NATIVE class filter (xUnit v3 takes `-class`; `--filter-class` is
// rejected and the non-zero exit scores every cold mutant Killed spuriously — the ColdFilterArgs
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
