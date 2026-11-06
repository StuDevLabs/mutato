namespace TraceIsolation;

// One warm mutant a test kills, one that survives, and one in a static initializer that has to run cold,
// so a traced run goes through every kind of process mutato starts.
public static class Calc
{
    public static readonly int Base = 10 + 5;

    public static int Add(int a, int b) => a + b;

    public static int Unpinned(int a) => a + 1;
}
