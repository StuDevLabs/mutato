namespace CoverageCrash;

// A trivial mutation target so build + instrument have something to chew on. The run never
// reaches the mutation phase — the baseline coverage pass aborts the worker (see the test).
public static class Calc
{
    public static int Add(int a, int b) => a + b;
}
