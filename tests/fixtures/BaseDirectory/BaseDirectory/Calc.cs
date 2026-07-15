namespace BaseDirectory;

// Ordinary mutatable logic so the fixture yields real warm mutants (a kill and a
// covered survivor). The POINT of the fixture is the base-directory guard in the test
// project, not this class — but a run needs mutants to reach a verdict at all.
public static class Calc
{
    public static int Add(int a, int b) => a + b;

    // Deliberately only partially pinned by the tests -> its mutants survive.
    public static int Scale(int n) => n * 2;
}
