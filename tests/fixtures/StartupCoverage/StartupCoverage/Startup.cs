namespace StartupCoverage;

// Swashbuckle (#123) fixture. Both methods execute ONLY during test-fixture construction —
// xunit builds class fixtures outside any test case, so the ambient test context is empty
// and their coverage records the "*" process sentinel, not a test uid. The engine must
// reroute such mutants to the cold phase (full suite, fresh process) instead of warm
// uid-scoping: "*" matches nothing, the warm run executes zero tests, and the passed-count
// gate could only guess. See ../StartupCoverage.Tests/StartupTests.cs for the mechanism
// and tests/Engine.Tests/StartupCoverageTests.cs for the assertions.
public static class Startup
{
    // Its startup-computed value IS pinned by a test -> the cold full-suite run fails ->
    // honestly Killed. '+' -> '-'.
    public static int BuildAnswer(int a, int b) => a + b;

    // Its startup-computed value is never pinned -> the cold run stays green -> an HONEST
    // survivor. Pre-reroute the gate scored this Killed on no evidence (the exact
    // dishonesty the reroute removes); revert the reroute and this flips back to Killed.
    // '+' -> '-'.
    public static int Retries(int n) => n + 1;
}
