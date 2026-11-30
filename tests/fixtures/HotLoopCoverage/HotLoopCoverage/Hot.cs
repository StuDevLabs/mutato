namespace HotLoopCoverage;

// Pins the Hit() lock convoy (Brighter's message pump slowed enough to fail ~48
// timing-window tests during COVER): one mutation point hammered millions of times
// while two threads run — recording must memoize per (mutant, test) per thread, not
// take the global lock on every hit.
public static class Hot
{
    // The += statement is the single hot mutation point: during the coverage pass
    // every iteration calls IsActive(id) -> Hit(id).
    public static long Hammer(int n)
    {
        long acc = 0;
        for (var i = 0; i < n; i++)
        {
            acc += 1;
        }

        return acc;
    }
}
