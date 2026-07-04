namespace LinqEdges;

// Pins the LINQ sibling-swap arity rules (Brighter InternalBus, CS1501) and the
// result-type trap (Count -> LongCount through a var local -> distant CS0266/CS1503).
public static class Edges
{
    // Predicate-less Any(): All() requires a predicate, so NO 'Any -> All' swap may
    // be offered here (the old arity check emitted uncompilable All()).
    public static bool HasItems(int[] xs) => xs.Any();

    // Predicated Any/All swap IS valid and must still be offered.
    public static bool HasPositive(int[] xs) => xs.Any(x => x > 0);

    // Count() must get NO swap at all: LongCount changes the result type, which
    // breaks compilation statements away from the mutation (see Describe).
    public static int HowMany(int[] xs) => xs.Count();

    // The distant-breakage shape: a var local fed by Count(), consumed as an int
    // argument two statements later — where a type-changing swap would surface as
    // an unattributable error and revert the whole file.
    public static string Describe(int[] xs)
    {
        var n = xs.Count();
        var label = "n=";
        return Render(label, n);
    }

    private static string Render(string label, int n) => label + n;

    // First(pred) <-> Last(pred) keeps matching arity and must still be offered.
    public static int FirstBig(int[] xs) => xs.First(x => x > 10);
}
