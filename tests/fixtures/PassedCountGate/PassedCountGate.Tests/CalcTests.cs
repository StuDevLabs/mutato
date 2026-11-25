using PassedCountGate;

namespace PassedCountGate.Tests;

// #110 / G-100 — the passed-count gate. A Survived verdict must PROVE its covering tests
// ran; a warm host silently skips any covering uid it can't match, so a zero-/subset-match
// RUN reports no failures yet exercised the mutant with fewer tests than covered it.
//
// The engine runs the coverage pass in its OWN worker process, then the warm mutant RUNs in
// FRESH worker processes. A process-scoped marker file cleanly separates the two: the first
// process to touch it is the coverage pass; every later process is a warm RUN. The engine
// harness deletes the marker before each run (see PassedCountGateTests).
public class CalcTests
{
    static readonly string Marker =
        Path.Combine(Path.GetTempPath(), "mutato-g100-passed-count-gate.marker");

    // The SOLE covering test of Calc.Drift. It runs for real exactly once — in the coverage
    // pass — pinning the '+' mutant as covered, then plants the marker. Every later process
    // (each warm mutant RUN) sees the marker and SKIPS, simulating a covering test that
    // silently does not execute under the active mutant (test-id drift). The RUN then reports
    // passed(0) < covering(1) with no failures: exactly the shape of a false Survived, which
    // the passed-count gate must refuse.
    [Fact]
    public void Drift_covering_test_runs_once_then_skips()
    {
        if (File.Exists(Marker))
        {
            Assert.Skip("covering test did not run under the active mutant (simulated test-id drift)");
        }

        File.WriteAllText(Marker, "seen");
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

    // #606 — runs Calc.Hidden, then skips itself in every process, the coverage pass included.
    [Fact]
    public void Hidden_runs_then_skips_itself()
    {
        _ = Calc.Hidden(2, 3);
        Assert.Skip("exercises Calc.Hidden, then skips itself at run time");
    }

    // #606 — Calc.Hidden's other cover: passes either way ('2 - 3' is not 0 either).
    [Fact]
    public void Hidden_is_not_zero()
    {
        Assert.NotEqual(0, Calc.Hidden(2, 3));
    }
}
