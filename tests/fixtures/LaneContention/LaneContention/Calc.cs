// LaneContention (#858): the code under test is trivial; what matters is that its tests run several times slower
// whenever another lane runs one at the same time, as tests that call their own database or container do.
namespace LaneContention;

public static class Calc
{
    // Killed: ContendedTests pins the sum.
    public static int Add(int a, int b) => a + b;

    // Survivor: ContendedTests calls it and never looks at the answer.
    public static string Describe(int x) => "n=" + x;
}
