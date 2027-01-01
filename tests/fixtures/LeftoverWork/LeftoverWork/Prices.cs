namespace LeftoverWork;

// A loop the first test leaves running calls Of on that test's execution context all through the second, which is the
// one that checks it. Every mutant here dies, and only if the second test is credited with its own calls.
public static class Prices
{
    public static int Of(int quantity) => quantity * 3;
}
