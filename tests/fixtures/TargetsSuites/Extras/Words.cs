namespace Extras;

// A target only All.Tests reaches. Its ids follow Core's in every suite (target order is by path), so a mutant here and
// one in Calc with the same local id are never active at once.
public static class Words
{
    public static bool IsLong(string s) => s.Length > 3;
}
