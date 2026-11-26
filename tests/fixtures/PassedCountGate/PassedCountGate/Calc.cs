namespace PassedCountGate;

// #110 / G-100 fixture. Three arithmetic '+' mutation points, each with a FORCED fate that
// exercises the passed-count gate: the orchestrator must not score a mutant Survived unless
// its covering tests actually ran. See ../PassedCountGate.Tests/CalcTests.cs for the
// mechanism and tests/Engine.Tests/PassedCountGateTests.cs for the assertions.
public static class Calc
{
    // Covered ONLY by Drift_covering_test_runs_once_then_skips, which runs in the coverage
    // pass but SKIPS in every later process (simulated test-id drift). The warm RUN then
    // executes 0 of its 1 covering tests with zero failures — pre-gate a false Survived,
    // post-gate a Killed. '+' -> '-'.
    public static int Drift(int a, int b) => a + b;

    // Control — an ordinary kill: a normal test pins the sum, and '3 - 4 != 7' fails.
    // The gate must leave failing verdicts untouched. '+' -> '-'.
    public static int Kept(int x, int y) => x + y;

    // Control — a real covered survivor: its one covering test runs and passes (at n=0,
    // '+' and '-' agree), so passed == covering and the gate must NOT convert it to a kill.
    // '+' -> '-'.
    public static int Blind(int n) => n + n;

    // #606 — covered by two tests: one that passes without killing it, and one that exercises it and then
    // ALWAYS skips itself, in the coverage pass too (Scriban's ScriptRewriterTests, which parse and then
    // Assert.Ignore). The skip can never pass, but it ran: the mutant must score Survived, not Killed as an
    // under-run. Unlike Drift's, this skip is no sign the test didn't run. '+' -> '-'.
    public static int Hidden(int p, int q) => p + q;
}
