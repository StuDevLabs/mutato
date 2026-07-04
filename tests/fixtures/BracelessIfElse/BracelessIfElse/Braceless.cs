namespace BracelessIfElse;

// Pins the dangling-else incident (Brighter SubscriberRegistry, 2026-07-04): statement
// schemata replacing the then-statement of a BRACE-LESS if/else must emit an outer
// block, or the original `else` re-binds to the schema's own `if` — silently changing
// behaviour with NO mutant active. Everything here is deliberately brace-less;
// do NOT "clean it up" to repo style, the missing braces ARE the fixture.
#pragma warning disable IDE0011 // Add braces — intentionally brace-less
public sealed class Registry
{
    private readonly Dictionary<string, List<string>> _map = new();

    // The exact incident shape: brace-less if/else whose THEN branch is a void-call
    // statement (StmtGuard schema) and whose ELSE adds the first entry. With the
    // dangling-else bug, `else` binds to the schema and every NEW key is dropped.
    public void Register(string key, string handler)
    {
        if (_map.TryGetValue(key, out var list))
            list.Add(handler);
        else
            _map.Add(key, new List<string> { handler });
    }

    public IReadOnlyList<string> Handlers(string key) =>
        _map.TryGetValue(key, out var l) ? l : [];
}

public sealed class Session(List<string> log) : IDisposable
{
    public void Touch() => log.Add("touch");
    public void Dispose() => log.Add("dispose");
}

public static class Braceless
{
    // Brace-less if / else if / else, void-call statement in every branch.
    public static string Bucket(int x, List<string> log)
    {
        if (x < 0)
            log.Add("neg");
        else if (x == 0)
            log.Add("zero");
        else
            log.Add("pos");
        return log[^1];
    }

    // Brace-less if/else whose THEN is a compound assignment (StmtSwitch schema).
    public static int Balance(int x)
    {
        var acc = 100;
        if (x > 0)
            acc += x;
        else
            acc -= 1;
        return acc;
    }

    // Brace-less for body: compound assignment.
    public static int SumTo(int n)
    {
        var total = 0;
        for (var i = 1; i <= n; i++)
            total += i;
        return total;
    }

    // Brace-less while body: ++ statement.
    public static int Advance(int n)
    {
        var i = 0;
        while (i < n)
            i++;
        return i;
    }

    // Brace-less using body: void-call statement.
    public static List<string> UseOnce()
    {
        var log = new List<string>();
        using (var s = new Session(log))
            s.Touch();
        return log;
    }
}
#pragma warning restore IDE0011
