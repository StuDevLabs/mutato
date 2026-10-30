namespace Engine.Tests;

/// <summary>
/// #363 — xunit.v3 major skew. The in-process xUnit host constructs mutato's OWN
/// xunit.v3.core (pinned to the 3.x line); a suite on 4.x loads a second copy beside it
/// and the host discovers none of that copy's [Fact]s — which used to publish
/// "baseline green (0 tests)" and 100% (#362). The fixture is ColdCctor rebuilt on
/// xunit.v3 4.0.2: auto-selection must step around the skew (route to the MTP host,
/// which reads the suite's own adapter) and score it exactly as ColdCctor scores, and an
/// explicit --host xunit across the skew must be refused with the diagnosis, not run.
/// </summary>
[NotInParallel("fixture:XunitV3Four")]
public class XunitV3FourTests
{
    [Test]
    public async Task Auto_selection_routes_a_newer_major_to_the_mtp_host_and_scores_it()
    {
        Harness.CleanFixture("XunitV3Four");
        var fx = Harness.Fixture("XunitV3Four");
        var scratch = Harness.ScratchDir("xunit-v3-four");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("XunitV3Four",
            "--project", Path.Combine(fx, "XunitV3Four", "XunitV3Four.csproj"),
            "--tests-project", Path.Combine(fx, "XunitV3Four.Tests", "XunitV3Four.Tests.csproj"),
            "--test-class", "XunitV3Four.Tests.ConfigTests",
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        // The reroute is announced, with both versions, so "host: mtp" on an xUnit suite is not a surprise.
        await Assert.That(r.StdOut).Contains("host: mtp — xunit.v3 4.0.2 beside the tests");
        // The suite actually RAN (revert Resolve's version gate and this reads "ran NO tests").
        await Assert.That(r.StdOut).Contains("baseline green (2 tests)");
        await Assert
            .That(r.ExitCode == 0)
            .IsTrue()
            .Because($"expected exit 0 (completed; survivors are not a failure), got {r.ExitCode}:\n" + r.Merged);

        var rows = Harness.ParseReport(report);
        // Same verdicts as ColdCctor: the cold -class scope holds on 4.x's native runner too.
        await Assert.That(rows).Contains(m => m.Replacement == "10 - 5" && m.Status == "Killed");
        await Assert.That(rows).Contains(m => m.Replacement == "2 - 3" && m.Status == "Survived");
    }

    [Test]
    public async Task Explicit_host_xunit_across_the_skew_is_refused_with_the_diagnosis()
    {
        Harness.CleanFixture("XunitV3Four");
        var fx = Harness.Fixture("XunitV3Four");

        var r = Harness.Mutate("XunitV3Four",
            "--project", Path.Combine(fx, "XunitV3Four", "XunitV3Four.csproj"),
            "--tests-project", Path.Combine(fx, "XunitV3Four.Tests", "XunitV3Four.Tests.csproj"),
            "--test-class", "XunitV3Four.Tests.ConfigTests",
            "--host", "xunit",
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdErr).Contains("--host xunit: the in-process xUnit v3 host is built against xunit.v3 3.");
        await Assert.That(r.StdErr).Contains("this suite deploys xunit.v3 4.0.2");
        // Refused up front — no worker was spawned, no baseline attempted.
        await Assert.That(r.StdOut).DoesNotContain("baseline");
        await Assert
            .That(r.ExitCode)
            .IsEqualTo(1)
            .Because($"expected exit 1 (refused), got {r.ExitCode}:\n" + r.Merged);
    }
}
