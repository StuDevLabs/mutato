namespace Engine.Tests;

/// <summary>
/// #362 — a green baseline must prove at least one test ran. The red-baseline gate only
/// tests for failures, so 0 passed / 0 failed used to sail through as "baseline green
/// (0 tests)" and publish a score (FusionCache on xunit.v3 4.x: 100%, 51 cold mutants
/// Killed off the host rejecting its own argv). Any host that discovers nothing —
/// a filter that matches nothing, an adapter that fails discovery quietly, a version
/// skew — must land on an abort, not a number.
///
/// Every host reports 0 tests when a --test-class matches nothing, so a class that does not
/// exist is the cheapest "discovered nothing" a fixture can produce.
/// </summary>
[NotInParallel("fixture:ColdCctor")]
public class ZeroTestBaselineTests
{
    [Test]
    [Arguments("mtp")]
    // #548: the in-process xUnit host used to die on an unhandled "test class not found" instead.
    [Arguments("xunit")]
    public async Task A_baseline_that_ran_no_tests_aborts_instead_of_scoring(string host)
    {
        Harness.CleanFixture("ColdCctor");
        var fx = Harness.Fixture("ColdCctor");
        var scratch = Harness.ScratchDir("zero-test-baseline");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("ColdCctor",
            "--project", Path.Combine(fx, "ColdCctor", "ColdCctor.csproj"),
            "--tests-project", Path.Combine(fx, "ColdCctor.Tests", "ColdCctor.Tests.csproj"),
            "--test-class", "ColdCctor.Tests.NoSuchClass",
            "--host", host,
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        // The abort names the host and the filter, so the cause is visible.
        await Assert.That(r.StdErr).Contains(
            $"baseline ran NO tests (host: {host}, test selection: --test-class ColdCctor.Tests.NoSuchClass)");
        await Assert.That(r.StdOut).Contains(
            "! baseline ran NO tests"); // the plain UI's own rendering, not "NOT green: 0 passed, 0 failed"
        await Assert.That(r.StdOut).DoesNotContain("baseline green");
        // Nothing was scored: no score line, no report, exit 1 (engine refused), not 0/2.
        await Assert.That(r.StdOut).DoesNotContain("score ");
        await Assert
            .That(File.Exists(report))
            .IsFalse()
            .Because("a run that never exercised the suite wrote a report:\n" + r.Merged);
        await Assert
            .That(r.ExitCode)
            .IsEqualTo(1)
            .Because($"expected exit 1 (aborted), got {r.ExitCode}:\n" + r.Merged);
    }

    [Test]
    public async Task Baseline_only_reports_a_zero_test_baseline_as_a_failure()
    {
        Harness.CleanFixture("ColdCctor");
        var fx = Harness.Fixture("ColdCctor");

        var r = Harness.Mutate("ColdCctor",
            "--project", Path.Combine(fx, "ColdCctor", "ColdCctor.csproj"),
            "--tests-project", Path.Combine(fx, "ColdCctor.Tests", "ColdCctor.Tests.csproj"),
            "--test-class", "ColdCctor.Tests.NoSuchClass",
            "--host", "mtp",
            "--baseline-only");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        // --baseline-only answers "would a real run be trustworthy?" — here the answer is no.
        await Assert.That(r.StdErr).Contains("baseline ran NO tests");
        await Assert
            .That(r.ExitCode)
            .IsEqualTo(1)
            .Because(
                $"--baseline-only should exit 1 (aborted) on a baseline that ran nothing, got {r.ExitCode}:\n" + r.Merged);
    }
}
