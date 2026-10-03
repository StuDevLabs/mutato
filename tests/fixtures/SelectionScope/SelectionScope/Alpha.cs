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

    // A guard clause (--guard-removal) and a plain assignment (--assignment-removal):
    // both gated operators, so a default run must emit NEITHER from this method. That
    // is the must-zero for operator selection — a gate that never binds looks exactly
    // like a gate that is open.
    public static int Clamp(int value, int limit)
    {
        if (value < 0)
        {
            return 0;
        }

        var capped = value;
        capped = Math.Min(capped, limit);
        return capped;
    }

    // A System.String sibling swap (--string-methods): gated too, so the default run must
    // emit no StringMethod row here. Parameters, not literals, so this line adds nothing
    // the default operators would see.
    public static bool Prefixed(string name, string prefix) => name.StartsWith(prefix);
}
