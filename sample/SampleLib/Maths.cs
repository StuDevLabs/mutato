namespace SampleLib;

/// <summary>
/// Pure functions with a variety of mutation points: arithmetic operators,
/// relational/equality comparisons, boolean logic, and constant returns.
/// Some are fully covered by tests, some deliberately under-tested, so the
/// resulting mutation score is meaningful (not 100%).
/// </summary>
public static class Maths
{
    // Arithmetic: + and *
    public static int Compute(int a, int b) => (a + b) * 2;

    // Relational: > (boundary-sensitive)
    public static bool IsPositive(int x) => x > 0;

    // Equality + boolean AND
    public static bool InRange(int x, int lo, int hi) => x >= lo && x <= hi;

    // Branch with relational + two constant returns
    public static string Classify(int score)
    {
        if (score >= 50)
        {
            return "pass";
        }

        return "fail";
    }

    // Multiple arithmetic ops + a modulo
    public static int Fizz(int n)
    {
        if (n % 15 == 0)
        {
            return 0;        // both fizz and buzz
        }

        if (n % 3 == 0)
        {
            return 1;         // fizz
        }

        if (n % 5 == 0)
        {
            return 2;         // buzz
        }

        return n;
    }

    // Loop with accumulation — interesting for arithmetic + relational mutants.
    public static int SumTo(int n)
    {
        var total = 0;
        for (var i = 1; i <= n; i++)
        {
            total += i;
        }

        return total;
    }

    // Deliberately under-tested: the off-by-one and the discount factor have
    // no asserting test, so mutants here should SURVIVE.
    public static decimal Discount(decimal price, int qty)
    {
        if (qty > 10)
        {
            return price * 0.9m;   // 10% off for bulk
        }

        return price;
    }
}
