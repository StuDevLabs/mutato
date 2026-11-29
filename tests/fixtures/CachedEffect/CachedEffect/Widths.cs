namespace CachedEffect;

// CACHED-EFFECT fixture (#569).
//
// Of() measures a text once and keeps the answer for the life of the process, as NodaTime's pattern cache keeps a
// parsed pattern and SmartFormat keeps the extension types it scanned for. Every test measures a text of its own, so a
// warm worker's first mutant to run Measure builds every entry; each mutant after it finds its covering tests' texts
// already measured and its own code never runs. Its tests pass, and without the reach check it reads Survived.
//
// The suite is idempotent, so the second unmutated pass would find Measure's mutants first-touch and route them cold.
// The engine test runs with --no-recheck, standing in for a suite the scan stands down on (SmartFormat's isn't
// idempotent) or first-touch mutants left warm over its budget. Spans is the shape the scan can't see at all.
//
// The guard's '>' -> '>=' is equivalent (no text is 1,000 characters long), so it survives wherever it runs. It is
// Measure's first mutant, and every Measure mutant has the same covering tests, so in one lane it runs first and fills
// the cache with correct widths: a kill would have left a worker the clean replay replaces.
public static class Widths
{
    private static readonly Dictionary<string, int> s_cache = new();

    public static int Of(string text)
    {
        lock (s_cache)
        {
            if (!s_cache.TryGetValue(text, out var width))
            {
                width = Measure(text);
                s_cache[text] = width;
            }

            return width;
        }
    }

    private static int Measure(string text)
    {
        if (text.Length > 1000)
        {
            throw new ArgumentException("too long", nameof(text));
        }

        var width = 0;
        foreach (var c in text)
        {
            if (c == '#')
            {
                width += 2;
                continue;
            }

            width++;
        }

        return width;
    }

    // CONTROL: uncached, so its mutant is killed in any worker.
    public static int Pad(int width) => width + 1;
}
