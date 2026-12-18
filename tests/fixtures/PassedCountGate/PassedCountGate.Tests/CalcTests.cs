using PassedCountGate;

namespace PassedCountGate.Tests;

public class CalcTests
{
    // Only the coverage pass should reach Calc.Drift. Its marker makes later workers in
    // the same run skip this test, simulating a covering test the host can no longer match.
    [Fact]
    public void Drift_covering_test_runs_once_then_skips()
    {
        if (Environment.GetEnvironmentVariable("PASSED_COUNT_GATE_MARKER") is { Length: > 0 } marker)
        {
            if (File.Exists(marker))
            {
                Assert.Skip("covering test did not run under the active mutant (simulated test-id drift)");
            }

            File.WriteAllText(marker, "seen");
        }

        Assert.Equal(5, Calc.Drift(2, 3));
    }

    // Control — an ordinary kill: the gate must leave failing verdicts untouched.
    [Fact]
    public void Kept_pins_the_sum()
    {
        Assert.Equal(7, Calc.Kept(3, 4));
    }

    // Control — a real covered survivor: its one covering test runs and passes, so
    // passed == covering and the gate does NOT convert it to a kill.
    [Fact]
    public void Blind_pins_only_zero()
    {
        Assert.Equal(0, Calc.Blind(0));
    }

    // A skip in the coverage pass lets the gate distinguish this test from Drift's missing cover.
    [Fact]
    public void Hidden_runs_then_skips_itself()
    {
        _ = Calc.Hidden(2, 3);
        Assert.Skip("exercises Calc.Hidden, then skips itself at run time");
    }

    // Calc.Hidden's other cover passes either way ('2 - 3' is not 0 either).
    [Fact]
    public void Hidden_is_not_zero()
    {
        Assert.NotEqual(0, Calc.Hidden(2, 3));
    }
}
