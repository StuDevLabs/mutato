namespace ColdBudget;

// A .cctor mutant reroutes to a COLD run — a fresh `dotnet exec tests.dll` replaying the WHOLE
// suite (a warm lane cannot re-run a static ctor). It is the only reason this fixture has a cold
// phase, and the cold phase is what its budgets are being measured for.
public static class Config
{
    // Killed, and killed FAST: ConfigTests pins the value, so this mutant's cold run has a failing
    // test almost at once and stops there (see ColdBail). It is deliberately not the mutant the
    // heartbeat is measured against — there is nothing left to heartbeat about.
    public static readonly int Threshold = 10 + 5;
}

// Survives on purpose: nothing asserts Seed, so this mutant's cold run has no failure to stop at and
// replays the suite to the end. That is what gives the cold phase a tail long enough to observe, now
// that a killed cold mutant exits at its first failing test.
public static class Untouched
{
    public static readonly int Seed = 2 + 3;
}

public static class Limits
{
    // An ordinary WARM mutant alongside the cold one, so the run exercises both phases.
    public static int Double(int x) => x * 2;
}
