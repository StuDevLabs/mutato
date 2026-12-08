namespace NUnitOldAdapter;

// Coverage attribution on NUnit3TestAdapter 3.10 (#855). Each method is called by exactly one test, and the tests run
// in a fixed order, so a host that credits a test's hits to the test before it (or to none) names the wrong test for
// every method here.
public static class Calc
{
    public static int Add(int a, int b) => a + b;

    public static int Triple(int n) => n * 3;

    public static int Square(int n) => n * n;
}
