namespace StaticLambda;

// Superpower's Numerics.IntegerInt64 shape (#608): a parser stored in a static property. The
// lambda runs at call time, every time it parses, not in the type initializer, so its mutants
// are scored warm like any method body. Named .cctor they each cost a full-suite cold run, and
// one no test calls read Survived instead of NoCoverage.
public static class Numerics
{
    // Called by a test: warm, Killed.
    public static Func<string, long> IntegerInt64 { get; } = input =>
    {
        long r = 0;
        foreach (var c in input)
        {
            r = r * 10 + (c - '0');
        }

        return r;
    };

    // Stored like IntegerInt64, but no test calls it: NoCoverage.
    public static Func<string, int> Untested { get; } = input => input.Length * 2;

    // Invoked inside the initializer itself: type initialization, so it stays cold (.cctor).
    public static readonly int Base = ((Func<int>)(() => 6 + 4))();
}
