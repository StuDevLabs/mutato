namespace GotoCaseConstSlot;

// Pins the literal-in-constant-slot gate for the `goto case <const>;` target (#96/#97,
// G-96b/G-97). The numeric-literal operator (--numeric-literals) rewrites a literal to a
// Sel(...) runtime switch; injected into a `goto case` target that is CS0150 "constant
// value expected", because a goto-case needs a compile-time constant. `InConstantContext`
// already guards the `case 5:` LABEL (CaseSwitchLabelSyntax) but the goto-case form is a
// GotoStatementSyntax the ancestor-walk otherwise never matches — so it must carry its own
// arm. With the backstop off (as this fixture runs), a gate regression re-emits that CS0150
// mutant and the instrumented build fails outright, so the guard is revert-verified.
//
// The `bump` literal sits in an ordinary expression slot and MUST still be mutated: a gate
// that over-fires (suppressing every literal in the method) would drop it and is caught too.
public static class Router
{
    public static int Classify(int code)
    {
        var bump = 100;         // ordinary slot -> Literal mutants (101 / 99) still offered
        switch (code)
        {
            case 0:
                goto case 5;    // const-required slot -> Sel() is CS0150 -> MUST be suppressed
            case 5:
                return bump;
            default:
                return -1;
        }
    }
}
