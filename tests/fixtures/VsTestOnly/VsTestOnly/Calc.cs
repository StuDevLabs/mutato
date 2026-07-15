namespace VsTestOnly;

// Verdicts are FORCED so the VSTest host run is fully predictable (arithmetic mutates
// `+` -> `-` only). The run is always scoped --test-class VsTestOnly.Tests.CalcTests.
public static class Calc
{
    // .cctor mutant (10 + 5 -> 10 - 5), KILLED cold: Threshold_pinned fails at 5. Cold
    // mutants must run through the VSTest-host one-shot — a VSTest test app's
    // auto-generated Main is EMPTY, so the usual cold `dotnet exec tests.dll` would run
    // nothing, exit 0, and score every cold mutant Survived.
    public static readonly int Threshold = 10 + 5;

    // KILLED warm: Adds and both theory rows pin a + b.
    public static int Add(int a, int b) => a + b;

    // SURVIVES warm, covered: Twice is pinned only at 0, where n + n == n - n.
    public static int Twice(int n) => n + n;
}

// SURVIVES cold: the scoped run never touches this type, so its initializer never even
// executes — the cold one-shot must exit 0. A scope leak (the always-red Tripwire
// running) or a dropped --test-class turns this Killed, which is exactly the drift the
// fixture pins.
public static class Untouched
{
    public static readonly int Seed = 2 + 3;
}
