namespace Engine.Tests;

/// <summary>
/// #110 / G-100 — the passed-count gate. A Survived verdict must PROVE its covering tests
/// ran: a warm host silently skips any covering uid it can't match, so a zero-/subset-match
/// RUN (test-id drift between the coverage pass and the run) reports no failures yet
/// exercised the mutant with fewer tests than covered it — a false Survived.
///
/// The fixture's Drift test is the sole cover of Calc.Drift and runs for real ONLY in the
/// coverage pass; every warm RUN skips it, so passed(0) &lt; covering(1). Pre-gate that
/// scored Survived; the gate re-checks once and, still short, scores it Killed — never a
/// clean survivor. Two controls prove the gate is surgical: an ordinary failing kill and a
/// genuinely covered survivor are both unchanged. Revert the gate and the Drift assertion
/// flips to Survived.
/// </summary>
public class PassedCountGateTests
{
    // Must match CalcTests.Marker in the fixture — a stale marker would make the coverage
    // pass skip Calc.Drift's cover too, degenerating the mutant to NoCoverage.
    static readonly string Marker =
        Path.Combine(Path.GetTempPath(), "mutato-g100-passed-count-gate.marker");

    [Fact]
    public void Under_run_would_be_survivor_is_gated_not_scored_survived()
    {
        Harness.CleanFixture("PassedCountGate");
        try { File.Delete(Marker); } catch { }
        var fx = Harness.Fixture("PassedCountGate");
        var scratch = Harness.ScratchDir("passed-count-gate");
        var report = Path.Combine(scratch, "report.json");

        try
        {
            var r = Harness.Mutate("PassedCountGate",
                "--project", Path.Combine(fx, "PassedCountGate", "PassedCountGate.csproj"),
                "--tests-project", Path.Combine(fx, "PassedCountGate.Tests", "PassedCountGate.Tests.csproj"),
                "--json", report,
                "--workers", "2");

            Assert.False(r.TimedOut, "mutato timed out:\n" + r.Merged);
            Assert.True(File.Exists(report), "mutato produced no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);
            Assert.Contains("baseline green", r.StdOut);

            var rows = Harness.ParseReport(report);
            string StatusOf(string replacement) =>
                Assert.Single(rows, m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

            // THE GATE: Calc.Drift's only covering test never ran under the mutant, so the
            // engine must NOT report a clean survivor. Revert the gate and this flips to
            // Survived (a mutant no test exercised, scored a false gap).
            Assert.Equal("Killed", StatusOf("a - b"));      // Drift: under-ran -> gated to Killed
            // Control — an ordinary kill is unchanged (a failing test, not the gate).
            Assert.Equal("Killed", StatusOf("x - y"));      // Kept: '3 - 4 != 7'
            // Control — a genuinely covered survivor is NOT over-killed by the gate.
            Assert.Equal("Survived", StatusOf("n - n"));    // Blind: passed == covering, at n=0 survives

            // The gate's re-check is surfaced, so a systematic drift is visible, not silent.
            Assert.Contains("under-ran", r.StdOut);
            // A survivor exists (Blind) -> the exit-code contract says 2.
            Assert.Equal(2, r.ExitCode);
        }
        finally { try { File.Delete(Marker); } catch { } }
    }
}
