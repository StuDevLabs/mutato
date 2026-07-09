namespace GenericTypeFilter;

// A non-generic sibling in a SEPARATE file. When the filter names Box, every mutant here
// must be EXCLUDED — that both proves the filter still scopes (didn't turn into match-all)
// and gives the report a distinct File to assert absence against.
public static class Plain
{
    public static int Double(int x) => x * 2;   // Arithmetic mutant — must not appear under a Box filter
}
