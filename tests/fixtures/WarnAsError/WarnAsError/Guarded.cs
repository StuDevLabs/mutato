namespace WarnAsError;

// Pins the warnaserror/nullable backstop revert (Brighter CS86xx): the IsActive() dispatch
// makes the null-check condition opaque to nullable flow analysis, so the compiler
// can no longer prove `s` non-null after the guard — CS8602 on every dereference
// below, fatal under TreatWarningsAsErrors. Before the fix that reverted these files
// wholesale (0 mutants); now the backstop judges REAL errors only and the mutated
// rsp compiles with /warn:0.
public static class Guarded
{
    public static int Len(string? s)
    {
        if (s == null)
        {
            return 0;
        }

        return s.Length + 1;
    }

    public static string Upper(string? s)
    {
        if (s is null || s.Length == 0)
        {
            return "";
        }

        return s.ToUpperInvariant();
    }
}
