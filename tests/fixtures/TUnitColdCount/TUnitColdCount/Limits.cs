namespace TUnitColdCount;

// Two `.cctor` mutants, so both run cold: a bare `dotnet exec` of TUnit's own runner, with --fail-fast.
// Max is pinned, so its run fails. Seed is not, so its run comes back green, and that green is what the
// fail-fast confirmation is about: the runner's summary has to show every test the baseline passed.
public static class Limits
{
    public static readonly int Max = 10 + 5;

    public static readonly int Seed = 2 + 3;
}
