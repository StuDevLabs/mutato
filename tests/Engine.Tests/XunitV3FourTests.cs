namespace Engine.Tests;

/// <summary>
/// #363 and #482 — xunit.v3 major skew. Mutato's own xunit.v3.core is pinned to the 3.x line; a host
/// on that copy loads a second xunit.v3.core for a 4.x suite and discovers none of its [Fact]s, which
/// used to publish "baseline green (0 tests)" and 100% (#362). So 4.x gets its own driver, loaded
/// beside the suite's own xUnit. The fixture is ColdCctor rebuilt on xunit.v3 4.0.2: auto-selection
/// must pick that driver and score it exactly as ColdCctor scores, and MTP must stay available.
/// </summary>
[NotInParallel("fixture:XunitV3Four")]
public class XunitV3FourTests
{
    [Test]
    public async Task Auto_selection_runs_a_4x_suite_in_process_and_scores_it()
    {
        var (r, report) = Run("xunit-v3-four");

        // The choice and the way out are announced.
        await Assert.That(r.StdOut).Contains("host: xunit — xunit.v3 4.0.2 beside the tests");
        await Assert.That(r.StdOut).Contains("--host mtp runs it through MTP instead");
        // The suite actually RAN (a host on the wrong xUnit reads "ran NO tests").
        await Assert.That(r.StdOut).Contains("baseline green (2 tests)");
        await AssertScored(r, report);
    }

    [Test]
    public async Task Explicit_host_mtp_is_still_the_fallback_for_a_4x_suite()
    {
        var (r, report) = Run("xunit-v3-four-mtp", "--host", "mtp");

        await Assert.That(r.StdOut).DoesNotContain("host: xunit");
        await Assert.That(r.StdOut).Contains("baseline green (2 tests)");
        await AssertScored(r, report);
    }

    private static async Task AssertScored(ProcResult r, string report)
    {
        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(r.ExitCode == 0)
            .IsTrue()
            .Because($"expected exit 0 (completed; survivors are not a failure), got {r.ExitCode}:\n" + r.Merged);

        var rows = Harness.ParseReport(report);
        // Same verdicts as ColdCctor: the --test-class scope holds on 4.x too, warm and cold.
        await Assert.That(rows).Contains(m => m.Replacement == "10 - 5" && m.Status == "Killed");
        await Assert.That(rows).Contains(m => m.Replacement == "2 - 3" && m.Status == "Survived");
    }

    private static (ProcResult Result, string Report) Run(string scratch, params string[] extra)
    {
        Harness.CleanFixture("XunitV3Four");
        var fx = Harness.Fixture("XunitV3Four");
        var report = Path.Combine(Harness.ScratchDir(scratch), "report.json");

        return (Harness.Mutate("XunitV3Four",
            [
                "--project", Path.Combine(fx, "XunitV3Four", "XunitV3Four.csproj"),
                "--tests-project", Path.Combine(fx, "XunitV3Four.Tests", "XunitV3Four.Tests.csproj"),
                "--test-class", "XunitV3Four.Tests.ConfigTests",
                "--json", report,
                "--workers", "2",
                .. extra,
            ]), report);
    }
}
