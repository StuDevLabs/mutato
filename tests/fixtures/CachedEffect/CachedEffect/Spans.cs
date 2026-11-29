namespace CachedEffect;

// The per-input shape (#569): Of() keeps each text's answer, as Widths does, but a test measures a new text on every
// run, so Measure runs in every warm run of its mutants and the first-touch scan sees it run in the second pass too.
// Only the pinned test's text comes from the cache. Each mutant after the equivalent one runs in its fresh-text test,
// which asserts nothing about the answer, and not in the pinned test that would kill it: without per-test reach it
// reads Survived. This is NodaTime's pattern cache, whose parser runs for each new pattern while a test's own pattern
// was parsed under an earlier mutant.
public static class Spans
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
}
