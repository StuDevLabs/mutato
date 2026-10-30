using System.Text.RegularExpressions;

namespace Engine.Tests;

/// <summary>
/// The second unmutated pass (`--recheck`, #170). Two signals fall out of running the suite twice
/// at baseline and diffing, and each gets a fixture engineered to produce exactly one of them:
///
/// <list type="bullet">
/// <item><b>FirstTouchCache</b> — an idempotent suite over a library with a static memo and a
/// <c>Lazy&lt;T&gt;</c>. The mutants inside those first-touch regions execute in pass 1 and not in
/// pass 2, so they must be found and rerouted cold; the deliberately-uncached control mutant must
/// NOT be, which is what catches a blanket false positive.</item>
/// <item><b>NonIdempotentSuite</b> — a suite whose tests accumulate into static state, so a second
/// unmutated run fails. mutato must say so and must REFUSE to reroute, because a pass-2 failure
/// makes the coverage diff meaningless (a test that died early never reached the code whose absence
/// would otherwise read as "first touch only").</item>
/// </list>
///
/// Unlike the isolation audit (see <see cref="IsolationAuditTests"/>), both signals here are
/// deterministic, so the positive cases are directly testable.
/// </summary>
public class RecheckTests
{
    [Test, NotInParallel("fixture:FirstTouchCache")]
    public async Task First_touch_mutants_are_found_and_rerouted_cold()
    {
        Harness.CleanFixture("FirstTouchCache");
        var scratch = Harness.ScratchDir("recheck-firsttouch");
        var report = Path.Combine(scratch, "report.json");
        var fx = Harness.Fixture("FirstTouchCache");

        var r = Harness.Mutate("FirstTouchCache",
            "--project", Path.Combine(fx, "FirstTouchCache", "FirstTouchCache.csproj"),
            "--tests-project", Path.Combine(fx, "FirstTouchCache.Tests", "FirstTouchCache.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            "--recheck");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(File.Exists(report))
            .IsTrue()
            .Because("no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);

        // This fixture IS idempotent, so the scan must run rather than bail on an idempotence failure.
        await Assert.That(r.StdOut).DoesNotContain("NOT idempotent").Because(
            "FirstTouchCache holds no accumulating test state — it must pass the idempotence check:\n" + r.Merged);

        var found = Regex.Match(r.StdOut, @"--recheck: (\d+) mutant\(s\) only execute on first touch");
        await Assert.That(found.Success).IsTrue().Because(
            "the static memo / Lazy regions must be detected as first-touch-only:\n" + r.Merged);
        await Assert.That(int.Parse(found.Groups[1].Value)).IsGreaterThan(0);

        // Rerouted, not merely reported: the whole point is that they get evaluated somewhere they
        // can be trusted. The fixture is tiny, so nothing should hit the reroute budget.
        var rerouted = Regex.Match(r.StdOut, @"→ (\d+) rerouted to cold full-suite runs");
        await Assert.That(rerouted.Success).IsTrue().Because("no reroute happened:\n" + r.Merged);
        await Assert.That(rerouted.Groups[1].Value).IsEqualTo(found.Groups[1].Value).Because(
            "a fixture this small must not trip the reroute budget — Found and Rerouted should match:\n" + r.Merged);

        // Every mutant still gets a real verdict. A first-touch mutant reported NoCoverage would mean
        // we had suppressed it (the retired lane-priming behaviour) rather than evaluated it.
        var mutants = Harness.ParseReport(report);
        await Assert.That(mutants.Count).IsGreaterThan(0);
        await Assert.That(mutants.Any(m => m.Status == "NoCoverage")).IsFalse().Because(
            "rerouting must PRESERVE these mutants in the score, not drop them to NoCoverage:\n" +
            string.Join("\n", mutants.Select(m => m.ToString())) + "\n" + r.Merged);
    }

    [Test, NotInParallel("fixture:NonIdempotentSuite")]
    public async Task Non_idempotent_suite_is_reported_and_blocks_rerouting()
    {
        Harness.CleanFixture("NonIdempotentSuite");
        var scratch = Harness.ScratchDir("recheck-nonidempotent");
        var report = Path.Combine(scratch, "report.json");
        var fx = Harness.Fixture("NonIdempotentSuite");

        var r = Harness.Mutate("NonIdempotentSuite",
            "--project", Path.Combine(fx, "NonIdempotentSuite", "NonIdempotentSuite.csproj"),
            "--tests-project", Path.Combine(fx, "NonIdempotentSuite.Tests", "NonIdempotentSuite.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            "--recheck");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);

        // The FIRST pass is green, so the run proceeds and scores normally — the idempotence failure
        // is a warning about trustworthiness, not a reason to refuse to run.
        await Assert.That(File.Exists(report)).IsTrue().Because(
            "a non-idempotent suite must still produce a report — the second pass is diagnostic:\n" + r.Merged);

        await Assert.That(r.StdOut).Contains("NOT idempotent in-process").Because(
            "the accumulating static state in this fixture's tests must be detected:\n" + r.Merged);

        // And it must NOT reroute on that evidence: pass-2 failures make the coverage diff unsound,
        // so silently cold-routing whatever looked absent would be acting on noise.
        await Assert.That(r.StdOut).DoesNotContain("only execute on first touch").Because(
            "a failed second pass invalidates the coverage diff — no reroute may be attempted:\n" + r.Merged);
    }

    [Test, NotInParallel("fixture:NonIdempotentSuite")]
    public async Task Baseline_only_still_reports_the_idempotence_verdict()
    {
        Harness.CleanFixture("NonIdempotentSuite");
        var fx = Harness.Fixture("NonIdempotentSuite");

        // `--baseline-only --recheck` is the cheapest useful trust check there is: "is this suite even
        // fit for warm mutation testing?", answered without mutating anything. It regressed once —
        // the second pass ran and the answer was thrown away, because --baseline-only returns before
        // the scan that used to do the reporting.
        var r = Harness.Mutate("NonIdempotentSuite",
            "--project", Path.Combine(fx, "NonIdempotentSuite", "NonIdempotentSuite.csproj"),
            "--tests-project", Path.Combine(fx, "NonIdempotentSuite.Tests", "NonIdempotentSuite.Tests.csproj"),
            "--baseline-only",
            "--recheck");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("NOT idempotent in-process").Because(
            "--baseline-only must not pay for the second pass and then discard its verdict:\n" + r.Merged);
        // The first pass is green, so --baseline-only's own contract still says success.
        await Assert.That(r.ExitCode).IsEqualTo(0);
    }
}
