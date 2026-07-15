namespace ColdHang;

public static class Widget
{
    // A static field initializer compiles into `.cctor` -> the `6 * 7` arithmetic mutant is
    // a COLD (.cctor) mutant, run through the cold one-shot subprocess.
    public static readonly int Seed = 6 * 7;

    // A plain warm mutant so the warm phase has work too.
    public static int Echo(int x) => x + 1;
}
