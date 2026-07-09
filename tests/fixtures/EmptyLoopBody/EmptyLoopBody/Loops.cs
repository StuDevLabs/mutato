namespace EmptyLoopBody;

// Pins the loop-guard empty-body rewrite (SuperLinq FillForward/FillBackward, 2026-07-09).
// A brace-less `for (…) ;` / `while (…) ;` advances an index with an empty body. The
// LoopWrapper injects `{ LoopStep(++__c); <body> }` around every loop body; if it re-emits
// the original empty statement the block becomes `{ LoopStep(…); ; }`, and the bare `;`
// trips MA0037 (fatal here) — before the fix that failed the instrumented build and reverted
// the whole file to zero mutants. The guard call replaces the empty body outright.
public static class Loops
{
    // Empty for-body: the mutants (Comparison on each `<`, Logical on `&&`) live on the
    // guarded loop, so the file must both compile AND keep them.
    public static int CountBelow(int[] xs, int target)
    {
        var i = 0;
        for (; i < xs.Length && xs[i] < target; i++)
            ;
        return i;
    }

    // Empty while-body: same shape through the WhileStatement path (the index advances
    // in the condition, so the body really is `;`).
    public static int FirstNonZero(int[] xs)
    {
        var i = 0;
        while (i < xs.Length && xs[i++] == 0)
            ;
        return i;
    }
}
