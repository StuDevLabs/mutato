namespace SelectionScope;

// Selection-sentinel fixture, file 1 of 2. The two files carry DISTINCT types with
// DISTINCT operators, so a scoped run's report says which input actually bound: a
// --files or --filter narrowing that never reached the wrapper reports Beta's mutants
// too, and one that over-narrowed reports neither. Keep the shapes here off Beta.
public static class Alpha
{
    public static int Add(int a, int b)
    {
        return a + b;
    }

    // A guard (--guard-removal; --force-conditionals forces it true), a plain assignment
    // (--assignment-removal) and a discarded-result call (--call-removal): all gated, so a
    // default run must emit NONE of them here. The must-zero for operator selection — a
    // gate that never binds looks exactly like a gate that is open. (Line 20 is pinned.)
    public static int Clamp(int value, int limit)
    {
        if (value < 0)
        {
            return 0;
        }

        var capped = value;
        capped = Math.Min(capped, limit);
        Seen.Add(capped);
        return capped;
    }

    private static readonly HashSet<int> Seen = new();

    // A DateTime unit swap (--date-time-units), gated too; Clamp's Math.Min above is the one
    // --math-methods site. Parameters, not literals, so this line adds nothing the default
    // operators would see.
    public static DateTime Later(DateTime start, double days) => start.AddDays(days);

    // A for incrementor (--for-increments), gated: exactly one Update row, and no default one,
    // since every other ++ is default-on Update. No condition, so --force-conditionals has
    // nothing to force here; the loop ends when xs runs out.
    private static int _ticks;

    public static void Spin(int[] xs)
    {
        for (var i = 0; ; i++)
        {
            _ticks += xs[i];
        }
    }

    // A computed local initializer (--initializer-value), gated: exactly one InitializerValue
    // row (trimmed -> ""). Clamp's `var capped = value;` copies a parameter, which the
    // operator leaves alone, so this is the only site.
    public static int Width(string s)
    {
        var trimmed = s.Trim();
        return trimmed.Length;
    }
}
