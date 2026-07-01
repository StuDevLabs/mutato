namespace GuardProbe;

// Proof that the loop / recursion guards fire from SOURCE-woven schemata, exactly
// as the retired IL weave did. Each method contains a mutation that turns it
// non-terminating; with the guards woven in, that mutant throws a CATCHABLE
// exception instead of hanging (loop) or hard-crashing the host (stack overflow).
public static class Guards
{
    // Loop guard. `n -= 1` is a compound-assignment mutation point -> `n += 1`,
    // which makes `while (n > 0)` never terminate. LoopStep trips the budget and
    // throws MutationLoopException.
    public static int CountDown(int n)
    {
        var steps = 0;
        while (n > 0)
        {
            n -= 1;
            steps += 1;
        }
        return steps;
    }

    // Recursion guard (expression-bodied). `n - 1` is an arithmetic mutation point
    // -> `n + 1`, so the argument grows without bound and the base case is never
    // hit. GuardStack throws InsufficientExecutionStackException before the real
    // overflow. Also exercises the arrow-body -> block conversion.
    public static long Factorial(int n) => n <= 1 ? 1 : n * Factorial(n - 1);

    // Loop guard inside a foreach body. `acc += x` -> `acc -= x` is harmless, but
    // this proves foreach loops are wrapped too (the guard is present regardless).
    public static int SumAll(int[] xs)
    {
        var acc = 0;
        foreach (var x in xs)
            acc += x;
        return acc;
    }
}
