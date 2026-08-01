namespace SinceScope;

// --since fixture: two small, well-separated methods so a test can assert that mutants
// from the UNTOUCHED one never appear in a scoped run. The integration test appends a
// third method at the end of this file and diffs against the committed state — keep
// these two stable and keep the file ending at the class brace.
public static class Calc
{
    public static int Add(int a, int b)
    {
        return a + b;
    }

    public static int Sub(int a, int b)
    {
        return a - b;
    }
}
