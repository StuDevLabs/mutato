namespace PinnedRefTf;

// One trivial method — the fixture exists to exercise TFM RESOLUTION (auto-detect must pick
// the pinned net8.0, not the lib's max net10.0), not the mutations. Keeping the surface tiny
// keeps the warm-host baseline cheap: the instrumented target is a down-level TFM, and
// re-running it in the net10 host is markedly slower on Linux CI than the host's own net10.0.
public static class Calc
{
    public static int Grow(int n) => n + 1;   // Arithmetic mutant — proves a catalog was built
}
