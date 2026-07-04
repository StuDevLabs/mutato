namespace SerialSuite;

// Small target so the run has real mutants; the runner-fidelity meat lives in the
// TEST project (xunit.runner.json + gate/order tests).
public static class Calc
{
    public static int Add(int a, int b) => a + b;

    public static bool Big(int x) => x > 100;
}
