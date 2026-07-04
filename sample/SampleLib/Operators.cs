namespace SampleLib;

/// <summary>
/// Exercises the construct types Stryker mutates, to compare operator coverage:
/// LINQ methods, null-coalescing, &amp;&amp;/||, !, ternary, boolean literals,
/// increment/compound-assignment, and side-effecting statements.
/// (Untested on purpose — this is for comparing what mutants each tool GENERATES.)
/// </summary>
public static class Ops
{
    // LINQ method mutations (First<->Last, Min<->Max, Count<->Sum, OrderBy<->OrderByDescending, Any<->All)
    public static int First(int[] xs) => xs.First();
    public static int Last(int[] xs) => xs.Last();
    public static int Min(int[] xs) => xs.Min();
    public static int Max(int[] xs) => xs.Max();
    public static int Count(int[] xs) => xs.Count();
    public static int Sum(int[] xs) => xs.Sum();
    public static IEnumerable<int> Ordered(int[] xs) => xs.OrderBy(x => x);
    public static bool Any(int[] xs) => xs.Any(x => x > 0);
    public static bool All(int[] xs) => xs.All(x => x > 0);

    // Null-coalescing (remove left)
    public static string Coalesce(string? a, string b) => a ?? b;

    // Logical && / ||
    public static bool And(bool a, bool b) => a && b;
    public static bool Or(bool a, bool b) => a || b;

    // Negate / unary !
    public static bool Not(bool a) => !a;

    // Ternary / conditional
    public static int Ternary(bool c) => c ? 10 : 20;

    // Boolean literals
    public static bool AlwaysTrue() => true;
    public static bool AlwaysFalse() => false;

    // Increment & compound assignment (arithmetic family)
    public static int Inc(int x)
    {
        x++;
        return x;
    }
    public static void Plus(ref int x) => x += 5;

    // Side-effecting statement (statement / block removal)
    public static void AddTo(List<int> list, int v) => list.Add(v);
}
