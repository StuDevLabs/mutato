namespace Engine.Tests;

/// <summary>
/// #821 — a green baseline whose coverage pass recorded no mutant at all must not score. Fixie's VSTest adapter runs
/// the tests in a child process of its own, so mutato's in-process coverage never saw the code run: "baseline green
/// (173 tests)", every mutant NoCoverage, 0.0%, exit 0, read as "this suite tests nothing". The run can't tell that
/// from a suite that never calls its target, which is what the ZeroCoverage fixture is: either way it refuses, as it
/// refuses a baseline that ran no tests (#362), and says what to check.
/// </summary>
[NotInParallel("fixture:ZeroCoverage")]
public class ZeroCoverageBaselineTests
{
    [Test]
    public async Task A_green_baseline_that_reached_no_mutant_aborts_instead_of_scoring()
    {
        Harness.CleanFixture("ZeroCoverage");
        var fx = Harness.Fixture("ZeroCoverage");
        var report = Path.Combine(Harness.ScratchDir("zero-coverage-baseline"), "report.json");

        var r = Harness.Mutate("ZeroCoverage",
            "--project", Path.Combine(fx, "ZeroCoverage", "ZeroCoverage.csproj"),
            "--test-project", Path.Combine(fx, "ZeroCoverage.Tests", "ZeroCoverage.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green (2 tests)");
        // The abort says what it saw and what to check: an adapter running the tests out of process, or tests that
        // never reach the target.
        await Assert.That(r.StdErr).Contains("no test reached any mutant");
        await Assert.That(r.StdErr).Contains("out of process");
        await Assert.That(r.StdErr).Contains("ZeroCoverage.csproj");
        // Nothing was scored: no score line, no report, exit 1 (no trustworthy result), not 0.
        await Assert.That(r.StdOut).DoesNotContain("score ");
        await Assert
            .That(File.Exists(report))
            .IsFalse()
            .Because("a run that never saw the target run wrote a report:\n" + r.Merged);
        await Assert
            .That(r.ExitCode)
            .IsEqualTo(1)
            .Because($"expected exit 1 (no trustworthy result), got {r.ExitCode}:\n" + r.Merged);
    }

    /// <summary>A run scoped by --filter (or --files, --since) instruments only that scope, so a scope no test reaches
    /// records nothing too; there it is untested code, the answer the run was asked for, and is scored.</summary>
    [Test]
    public async Task A_scoped_run_over_code_no_test_reaches_is_scored()
    {
        Harness.CleanFixture("ZeroCoverage");
        var fx = Harness.Fixture("ZeroCoverage");

        var r = Harness.Mutate("ZeroCoverage",
            "--project", Path.Combine(fx, "ZeroCoverage", "ZeroCoverage.csproj"),
            "--test-project", Path.Combine(fx, "ZeroCoverage.Tests", "ZeroCoverage.Tests.csproj"),
            "--filter", "ZeroCoverage.Calc",
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdErr).DoesNotContain("no test reached any mutant");
        await Assert.That(r.StdOut).Contains("score ");
        await Assert.That(r.ExitCode).IsNotEqualTo(1).Because(r.Merged);
    }

    /// <summary>`mutato doctor --run` runs the baseline under --baseline-only: the refusal still hands it the suite's
    /// timings, so it reports the suite as timed, not as a pass that never finished.</summary>
    [Test]
    public async Task Doctor_still_times_a_suite_whose_baseline_reached_no_mutant()
    {
        Harness.CleanFixture("ZeroCoverage");
        var fx = Harness.Fixture("ZeroCoverage");

        var r = Harness.Run("dotnet",
            ["exec", Harness.MutateDll, "doctor", "--run", "--plain",
                "--project", Path.Combine(fx, "ZeroCoverage", "ZeroCoverage.csproj"),
                "--test-project", Path.Combine(fx, "ZeroCoverage.Tests", "ZeroCoverage.Tests.csproj")],
            fx, timeoutSec: 420);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdErr).Contains("no test reached any mutant");
        await Assert.That(r.StdOut).Contains("ZeroCoverage.Tests, timed").Because(r.Merged);
        await Assert.That(r.StdOut).DoesNotContain("didn't finish").Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(1).Because(r.Merged);
    }

    [Test]
    public async Task Baseline_only_reports_a_baseline_that_reached_no_mutant_as_a_failure()
    {
        Harness.CleanFixture("ZeroCoverage");
        var fx = Harness.Fixture("ZeroCoverage");

        var r = Harness.Mutate("ZeroCoverage",
            "--project", Path.Combine(fx, "ZeroCoverage", "ZeroCoverage.csproj"),
            "--test-project", Path.Combine(fx, "ZeroCoverage.Tests", "ZeroCoverage.Tests.csproj"),
            "--baseline-only");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        // --baseline-only answers "would a real run be trustworthy?": here the answer is no.
        await Assert.That(r.StdErr).Contains("no test reached any mutant");
        await Assert
            .That(r.ExitCode)
            .IsEqualTo(1)
            .Because($"--baseline-only should exit 1 on a baseline that reached no mutant, got {r.ExitCode}:\n"
                + r.Merged);
    }
}
