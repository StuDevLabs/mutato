namespace GenericTypeFilter;

// A generic type. Its declaring-type display name (what the type --filter matches
// against) is "GenericTypeFilter.Box<T>" — the '<T>' suffix. Before the arity-insensitive
// fix, a bare filter "GenericTypeFilter.Box" matched neither `==` nor `StartsWith(f + ".")`,
// so EVERY mutant in a generic type was silently dropped (whole generic-struct libraries —
// LINQ operators, etc. — were unfilterable). The filter must scope to this type.
public struct Box<T>
{
    public int Count;

    public bool AtLeast(int n) => Count >= n;   // Comparison mutant
    public int Grow() => Count + 1;             // Arithmetic mutant
}
