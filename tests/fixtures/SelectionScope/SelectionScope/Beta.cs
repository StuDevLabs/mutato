namespace SelectionScope;

// Selection-sentinel fixture, file 2 of 2 — the "should have been excluded" side. Its
// only operator is Arithmetic on `-`, which Alpha never emits, so a single row is enough
// to prove a narrowing leaked.
public static class Beta
{
    public static int Sub(int a, int b)
    {
        return a - b;
    }
}
