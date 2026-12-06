// SlowClassFixture (#820): the code under test is trivial; what matters is the test class's fixture,
// which takes seconds to start (a database container, in the corpus), as every warm run builds it again.
namespace SlowClassFixture;

public static class Calc
{
    // Killed: SlowTests pins the sum.
    public static int Add(int a, int b) => a + b;

    // Survivor: SlowTests calls it and never looks at the answer.
    public static string Describe(int x) => "n=" + x;
}
