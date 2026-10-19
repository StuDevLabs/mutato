namespace KnownVerdicts;

// Invariant B fixture: every mutation point below has a FORCED fate — either a test
// pins the exact behaviour (KILLED) or the test gap is deliberate and commented
// (SURVIVED). The full expected set lives in ../expected-mutants.tsv; when an
// operator is intentionally added/changed, regenerate it in the same PR
// (UPDATE_EXPECTED_MUTANTS=1 dotnet test tests/Engine.Tests) and review the diff.
// Editing THIS file shifts line numbers — regenerate the expectation then too.
public static class Verdicts
{
    // Arithmetic '+ -> -': KILLED (Add(2,3)==5 pins it; mutant returns -1).
    public static int Add(int a, int b) => a + b;

    // Arithmetic '+ -> -', '* -> /' and Return '-> 0': all SURVIVE — the only test
    // uses zero operands, where every variant returns 0 (deliberate gap).
    public static int ZeroBlind(int a, int b) => (a + b) * 2;

    // Comparison '> -> >=' KILLED (x=0) and '> -> <=' KILLED (x=1).
    public static bool IsPositive(int x) => x > 0;

    // Comparison '>= -> >': SURVIVES (boundary x=10 deliberately untested);
    // '>= -> <': KILLED (x=11).
    public static bool AtLeastTen(int x) => x >= 10;

    // Equality '== -> !=': KILLED (IsZero(0) pins true).
    public static bool IsZero(int x) => x == 0;

    // Logical '&& -> ||' + both comparisons' pairs: all five KILLED
    // ((1,1)/(0,1)/(1,0) cover every variant).
    public static bool BothPositive(int a, int b) => a > 0 && b > 0;

    // Logical '|| -> &&' + both comparisons' pairs: all five KILLED
    // ((-1,0)/(0,-1)/(0,0) cover every variant).
    public static bool EitherNegative(int a, int b) => a < 0 || b < 0;

    // Boolean 'true -> false': KILLED.
    public static bool Enabled() => true;

    // Boolean 'false -> true': SURVIVES — the test only pins that two calls agree
    // (deliberate gap: the literal's value is never asserted).
    public static bool Fallback() => false;

    // String '"hello" -> ""': KILLED (exact-match assert).
    public static string Greet() => "hello";

    // String '"tag" -> ""': SURVIVES (test only asserts non-null — deliberate gap).
    public static string Tag() => "tag";

    // Unary '!x -> x': KILLED.
    public static bool IsOff(bool on) => !on;

    // Linq 'First() -> Last()': KILLED ([1,2] pins 1).
    public static int Head(int[] xs) => xs.First();

    // Linq 'Min() -> Max()': KILLED ([1,2] pins 1).
    public static int Smallest(int[] xs) => xs.Min();

    // Linq 'Last() -> First()': SURVIVES — only tested with a single-element array,
    // where First==Last (deliberate gap).
    public static int Tail(int[] xs) => xs.Last();

    // Assignment '+= -> -=': KILLED ([1,2] pins 3; mutant returns -3).
    public static int Accumulate(int[] xs)
    {
        var t = 0;
        foreach (var x in xs)
        {
            t += x;
        }

        return t;
    }

    // Update 'x++ -> x--': KILLED (Next(1) pins 2; mutant returns 0).
    public static int Next(int x)
    {
        x++;
        return x;
    }

    // BlockRemoval 'remove Add()': KILLED (the sink's contents are asserted).
    public static void Push(List<int> sink, int v)
    {
        sink.Add(v);
    }

    // BlockRemoval 'remove Add()': SURVIVES (only the return value is asserted —
    // deliberate gap). Arithmetic '+ -> -' on the return: KILLED.
    public static int CountUp(List<int> sink, int v)
    {
        sink.Add(v);
        return v + 1;
    }
}

// Cold-path (.cctor) mutant, KILLED: the test asserts Cap==100, and the cold
// subprocess run fails under '90 - 10'.
public static class Limits
{
    public static readonly int Cap = 90 + 10;
}

// Cold-path (.cctor) mutant, SURVIVES: no test ever touches this type, so its
// initializer never even runs in the mutant's cold process (deliberate gap).
public static class Dormant
{
    public static readonly int Seed = 7 - 3;
}
