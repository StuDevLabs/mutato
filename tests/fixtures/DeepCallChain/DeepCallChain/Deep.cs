namespace DeepCallChain;

// Pins the guard-gating incident (49 Brighter baseline failures): the recursion/loop
// guards woven into mutated methods exist to kill runaway MUTANTS — with NO mutant
// active they must be inert (gated on ActiveId != 0). Deep-but-legitimate recursion
// and loops far past the 1M iteration budget must pass the baseline untouched.
public static class Deep
{
    // ~200 frames of legitimate recursion; the mutation point in the body makes the
    // GuardRewriter weave GuardStack() at entry.
    public static int CountDown(int n) => n <= 0 ? 0 : CountDown(n - 1) + 1;

    // A tight loop iterating WELL past the 1M loop budget; the mutation point inside
    // the body makes the LoopWrapper weave LoopStep() at the back-edge.
    public static long SumOdd(int iterations)
    {
        long acc = 0;
        for (var i = 0; i < iterations; i++)
        {
            if (i % 2 == 1)
            {
                acc += 1;
            }
        }

        return acc;
    }
}
