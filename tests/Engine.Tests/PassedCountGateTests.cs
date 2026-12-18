namespace Engine.Tests;

/// <summary>
/// The passed-count gate. A Survived verdict must PROVE its covering tests
/// ran: a warm host silently skips any covering uid it can't match, so a zero-/subset-match
/// RUN (test-id drift between the coverage pass and the run) reports no failures yet
/// exercised the mutant with fewer tests than covered it — a false Survived.
///
/// The fixture's Drift test is the sole cover of Calc.Drift and runs for real ONLY in the
/// coverage pass; every warm RUN skips it, so passed(0) &lt; covering(1). Ungated that
/// scores Survived; the gate re-checks once and, still short, scores it Killed — never a
/// clean survivor. Two controls prove the gate is surgical: an ordinary failing kill and a
/// genuinely covered survivor are both unchanged. Revert the gate and the Drift assertion
/// flips to Survived.
///
/// Calc.Hidden is covered by a test that skips itself in every process, the coverage pass
/// included. That skip never passes, but it ran, so it must not make the mutant an under-run: it
/// scores Survived. Drift's skip, from a test that passed in the
/// coverage pass, still counts as not run. Both on the native xUnit v3 host and on the MTP host.
/// </summary>
[NotInParallel("fixture:PassedCountGate")]
public class PassedCountGateTests
{
    // Must match CalcTests.Marker in the fixture — a stale marker would make the coverage
    // pass skip Calc.Drift's cover too, degenerating the mutant to NoCoverage.
    static readonly string Marker =
        Path.Combine(Path.GetTempPath(), "mutato-g100-passed-count-gate.marker");

    [Test]
    [Arguments("native", new string[0])]
    [Arguments("mtp", new[] { "--host", "mtp" })]
    public async Task Under_run_would_be_survivor_is_gated_not_scored_survived(string host, string[] extra)
    {
        Harness.CleanFixture("PassedCountGate");
        try
        {
            File.Delete(Marker);
        }
        catch { }
        var fx = Harness.Fixture("PassedCountGate");
        var scratch = Harness.ScratchDir("passed-count-gate-" + host);
        var report = Path.Combine(scratch, "report.json");
        var marker = Path.Combine(scratch, "drift.marker");

        try
        {
            string[] args =
            [
                "--project", Path.Combine(fx, "PassedCountGate", "PassedCountGate.csproj"),
                "--test-project", Path.Combine(fx, "PassedCountGate.Tests", "PassedCountGate.Tests.csproj"),
                "--json", report,
                "--workers", "2",
                .. extra,
            ];
            var r = Harness.Mutate("PassedCountGate", args);

            await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
            await Assert
                .That(File.Exists(report))
                .IsTrue()
                .Because("mutato produced no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);
            await Assert.That(r.StdOut).Contains("baseline green");
            await Assert
                .That(File.Exists(marker))
                .IsTrue()
                .Because("the coverage pass must leave its marker in this run's scratch directory");

            var rows = Harness.ParseReport(report);

            string StatusOf(string replacement) =>
                rows.Single(m => m.File == "Calc.cs" && m.Replacement == replacement).Status;

            // THE GATE: Calc.Drift's only covering test never ran under the mutant, so the
            // engine must NOT report a clean survivor. Revert the gate and this flips to
            // Survived (a mutant no test exercised, scored a false gap).
            await Assert.That(StatusOf("a - b")).IsEqualTo("Killed"); // Drift: under-ran -> gated to Killed
            // Control — an ordinary kill is unchanged (a failing test, not the gate).
            await Assert.That(StatusOf("x - y")).IsEqualTo("Killed"); // Kept: '3 - 4 != 7'
            // Control — a genuinely covered survivor is NOT over-killed by the gate.
            await Assert.That(StatusOf("n - n")).IsEqualTo("Survived"); // Blind: passed == covering, at n=0 survives
            // A covering test that skips itself in the baseline too ran; it is no under-run.
            await Assert.That(StatusOf("p - q")).IsEqualTo("Survived");

            // The gate's re-check is surfaced, so a systematic drift is visible, not silent.
            await Assert.That(r.StdOut).Contains("under-ran");
            // A survivor exists (Blind); with no break threshold the run still exits 0.
            await Assert.That(r.ExitCode).IsEqualTo(0);
        }
        finally
        {
            try
            {
                File.Delete(Marker);
            }
            catch { }
        }
    }
}
