// LaneTimeouts (#854): the code under test is trivial; what matters is that its tests run many times slower whenever
// another lane runs one at the same time, as tests do that wait on a machine-wide lock another lane's mutant holds, or
// share cores another lane's mutant spins on.
namespace LaneTimeouts;

public static class Label
{
    // Survivors: the tests call these and never look at the answer.
    public static string Describe(int x) => "n=" + x;

    public static int Twice(int x) => x * 2;
}
