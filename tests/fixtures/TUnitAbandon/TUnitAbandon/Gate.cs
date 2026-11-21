namespace TUnitAbandon;

// Mutants here hang their test in the ways a warm run can hang (#534). A mutant that skips the SetResult,
// or makes the condition false, leaves the task pending for good: the awaiting test sleeps with nothing on
// CPU, and the worker can abandon the run. A mutant that makes PauseMs long sleeps too, but wakes later,
// under whichever mutant runs then: the next mutant's hang, here. A mutant that makes Ready false makes
// its test spin in test code, which no woven guard reaches: that one has to end with its worker. The
// slowest tests' mutants run first, so Ready's spin and Sub's kills come before the hangs.
public static class Gate
{
    public static int PauseMs(bool slow) => slow ? 2000 : 0;

    public static Task<int> DoubleAsync(int x)
    {
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (x > 0)
        {
            tcs.SetResult(x * 2);
        }

        return tcs.Task;
    }

    public static int Add(int a, int b) => a + b;

    public static int Sub(int a, int b) => a - b;

    public static bool Ready(int x) => x > 0;
}
