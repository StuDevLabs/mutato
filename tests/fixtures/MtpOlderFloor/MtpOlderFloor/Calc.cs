namespace MtpOlderFloor;

/// <summary>Tiny fully-tested surface — every mutant here should be Killed, so any
/// Survived/verdict drift under an older-than-floor MTP is loud (the fixture's job is
/// the bind, not verdict subtlety). Deliberately identical in shape to
/// MtpRollForward's, so the two fixtures differ only in the MTP version they deploy.</summary>
public static class Calc
{
    public static int Add(int a, int b) => a + b;

    public static bool IsPositive(int x) => x > 0;
}
