namespace ColdBudget;

// A .cctor mutant reroutes to a COLD run — a fresh `dotnet exec tests.dll` replaying the WHOLE
// suite (a warm lane cannot re-run a static ctor). It is the only reason this fixture has a cold
// phase, and the cold phase is what its budgets are being measured for.
public static class Config
{
    // Killed: ConfigTests pins the value.
    public static readonly int Threshold = 10 + 5;
}

public static class Limits
{
    // An ordinary WARM mutant alongside the cold one, so the run exercises both phases.
    public static int Double(int x) => x * 2;
}
