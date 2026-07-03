namespace E15Target;

/// <summary>
/// The instrumentation target for the Cecil static-rewrite spike. Deliberately
/// exercises the two things the Harmony transpiler currently handles for us and
/// that a static rewrite must preserve by hand:
///   * a loop (back-edge) -> loop-guard injection,
///   * a try/catch/finally -> exception-handler region boundaries must survive
///     the IL insertion.
/// Plus plain arithmetic / comparison / branch / string points to prove the
/// schemata weave and the active-mutant flip.
/// </summary>
public static class Targets
{
    // Arithmetic: + and *  (mul -> div, add -> sub ...)
    public static int Compute(int a, int b) => (a + b) * 2;

    // Branch + relational + two string returns.
    public static string Classify(int score)
    {
        if (score >= 50) return "pass";
        return "fail";
    }

    // Loop: the `i <= n` back-edge gets a loop guard. An `i++ -> i--` style
    // mutant would loop forever; the guard must trip and throw instead of
    // hanging the host.
    public static int SumTo(int n)
    {
        var total = 0;
        for (var i = 1; i <= n; i++)
            total += i;
        return total;
    }

    // try / catch / finally: arithmetic mutation points sit inside protected
    // regions. The rewrite must keep every handler boundary valid after it
    // splices schemata IL in.
    public static int SafeDivide(int a, int b)
    {
        try
        {
            return a / b;          // div -> mul changes behaviour AND removes the throw
        }
        catch (DivideByZeroException)
        {
            return -1;
        }
        finally
        {
            LastDivisorSum = a + b; // arithmetic inside a finally block
        }
    }

    public static int LastDivisorSum;

    // Recursion: the `n - 1` is a Sub mutation point. Flipping it to `n + 1`
    // makes the recursion never reach the base case -> unbounded recursion ->
    // StackOverflow (uncatchable) without the recursion guard. With the guard,
    // it becomes a catchable throw = mutant killed, host survives.
    public static long Factorial(int n)
    {
        if (n <= 1) return 1;
        return n * Factorial(n - 1);
    }
}
