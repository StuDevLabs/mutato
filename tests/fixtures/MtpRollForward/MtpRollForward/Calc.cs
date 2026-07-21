namespace MtpRollForward;

/// <summary>Tiny fully-tested surface — every mutant here should be Killed, so any
/// Survived/verdict drift under the isolated host is loud (the fixture's job is the
/// MTP roll-forward bind, not verdict subtlety).</summary>
public static class Calc
{
    public static int Add(int a, int b) => a + b;

    public static bool IsPositive(int x) => x > 0;
}
