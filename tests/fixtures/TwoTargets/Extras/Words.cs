using Core;

namespace Extras;

// The other target. Its ids follow Core's in the run (target order is by path), so a mutant here and one in Calc with
// the same local id must never be active at once.
public static class Words
{
    public static bool IsLong(string s) => s.Length > 3;

    public static int Twice(int x) => Calc.Add(x, x);
}
