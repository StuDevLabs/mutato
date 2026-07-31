namespace ColdBail;

// Two `.cctor` mutants, which run COLD (a warm host cannot re-run a static initializer): a fresh
// process replaying the whole suite, once per mutant. This fixture is about how such a run ENDS,
// and it has to end two different ways — see HangTests for the wait that makes both interesting.

// Pinned: ConfigTests asserts Threshold, so the cold run for this mutant has a test that fails
// within milliseconds of the suite starting. The run must stop THERE — the verdict is decided and
// the rest of the suite (including the test that never returns) is waste.
public static class Config
{
    public static readonly int Threshold = 10 + 5;
}

// Deliberately unpinned — no test asserts Seed, so the cold run for this mutant never sees a
// failure and has nothing to bail on. It is the case the first-failure exit cannot help with, so
// it exercises the other guard: the suite goes silent and the stall window is what ends it.
public static class Untouched
{
    public static readonly int Seed = 2 + 3;
}
