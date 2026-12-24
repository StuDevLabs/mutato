using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The report's statusReason line: which path decided a verdict and on what evidence, so a
/// disputed kill reads off the report instead of needing scoped re-runs to diagnose.
/// </summary>
public class VerdictReasonTests
{
    [Test]
    public async Task A_warm_kill_quotes_the_first_failing_tests_message()
    {
        var r = new RunResult(1, 0, 1, Cancelled: false, "T.Worlds", "T.Worlds — Too many concurrent Worlds");
        await Assert.That(VerdictReason.Warm("warm lane", r, 250))
            .IsEqualTo("warm lane: T.Worlds — Too many concurrent Worlds");
    }

    [Test]
    public async Task A_warm_kill_the_framework_reported_without_a_result_says_so()
    {
        // MTP's exit code 2 with the failing message dropped by a fail-fast teardown.
        var r = new RunResult(1, 0, 1, Cancelled: false);
        await Assert.That(VerdictReason.Warm("warm lane", r, 250))
            .IsEqualTo("warm lane: the framework reported a failing test, but no result reached mutato");
    }

    [Test]
    public async Task A_warm_kill_whose_failure_carried_no_message_names_the_test()
    {
        // MTP's per-test timeout state: a failing result with a uid and no diagnostic text.
        var r = new RunResult(1, 0, 1, Cancelled: false, "T.Slow");
        await Assert.That(VerdictReason.Warm("warm lane", r, 250))
            .IsEqualTo("warm lane: T.Slow failed without a message");
    }

    [Test]
    public async Task A_cooperative_timeout_names_the_budgets_without_claiming_which_expired()
    {
        var r = new RunResult(1, 0, 0, Cancelled: true);
        await Assert.That(VerdictReason.Warm("warm lane", r, 250))
            .IsEqualTo(
                "warm lane: cooperative timeout — cancelled at a budget (its 250 ms run budget, or a covering test's own)");
    }

    [Test]
    public async Task A_survivor_says_how_many_covering_tests_passed()
    {
        var r = new RunResult(1, 3, 0, Cancelled: false);
        await Assert.That(VerdictReason.Warm("warm lane, re-scored after a cooperative timeout", r, 250))
            .IsEqualTo("warm lane, re-scored after a cooperative timeout: all 3 covering test(s) passed");
    }

    [Test]
    public async Task A_cold_route_names_why_the_mutant_went_cold()
    {
        await Assert.That(VerdictReason.ColdRoute(isCctor: true, isStaticInit: false, outsideTestContext: true))
            .IsEqualTo("cold one-shot (static constructor)");
        await Assert.That(VerdictReason.ColdRoute(isCctor: false, isStaticInit: true, outsideTestContext: false))
            .IsEqualTo("cold one-shot (static-initialization helper)");
        await Assert.That(
                VerdictReason.ColdRoute(isCctor: false, isStaticInit: false, outsideTestContext: true, isLazyInit: true))
            .IsEqualTo("cold one-shot (lazy static initialization)");
        await Assert.That(VerdictReason.ColdRoute(isCctor: false, isStaticInit: false, outsideTestContext: true))
            .IsEqualTo("cold one-shot (covered outside any test context)");
        await Assert.That(
                VerdictReason.ColdRoute(
                    isCctor: false,
                    isStaticInit: false,
                    outsideTestContext: false,
                    underTypeInit: true))
            .IsEqualTo("cold one-shot (survived its tests, but ran under a type initializer)");
        await Assert.That(VerdictReason.ColdRoute(isCctor: false, isStaticInit: false, outsideTestContext: false))
            .IsEqualTo("cold one-shot (first-touch only)");
    }

    private static string WarmPath(SweepKind kind = SweepKind.Scoring, KillReread reread = KillReread.None,
        SurvivorRead survivor = SurvivorRead.None, bool cleanReplayed = false, bool sharedRedecided = false,
        int carriedFrom = 0, bool fileReadVoided = false, bool trustedKill = false, bool requeued = false,
        KillReread freshKill = KillReread.None) =>
        VerdictReason.WarmPath(kind, reread, survivor, cleanReplayed, sharedRedecided, carriedFrom, fileReadVoided,
            trustedKill, requeued, freshKill);

    [Test]
    public async Task A_warm_verdict_names_the_read_that_decided_it()
    {
        await Assert.That(WarmPath()).IsEqualTo("warm lane");
        await Assert.That(WarmPath(reread: KillReread.WarmFirst))
            .IsEqualTo("fresh worker, a warm-first kill read a second time");
        await Assert.That(WarmPath(freshKill: KillReread.WarmFirst))
            .IsEqualTo("fresh worker, a warm-first kill");
        await Assert.That(WarmPath(freshKill: KillReread.OffFlow))
            .IsEqualTo("fresh worker, a kill hit off its test's flow");
        await Assert.That(WarmPath(freshKill: KillReread.Survivor))
            .IsEqualTo("fresh worker, a kill of last run's survivor");
        await Assert.That(WarmPath(survivor: SurvivorRead.LastRunKill))
            .IsEqualTo("fresh worker, a survivor of last run's kill read a second time");
        await Assert.That(WarmPath(carriedFrom: 12))
            .IsEqualTo("fresh worker, re-decided after a failure carried over from an earlier run of mutant #12");
        await Assert.That(WarmPath(SweepKind.AloneRescore)).StartsWith(
            "warm lane, re-scored alone after a timeout kill");
    }

    [Test]
    public async Task A_re_decision_outranks_the_read_it_followed()
    {
        // The clean replay re-decided a warm-first re-read: that is what decided the verdict.
        await Assert.That(WarmPath(reread: KillReread.WarmFirst, cleanReplayed: true))
            .StartsWith("fresh worker, re-decided after its failing test failed again");
        await Assert.That(WarmPath(SweepKind.SharedFailureRecheck, carriedFrom: 3))
            .StartsWith("fresh worker, re-decided after failing word for word");
        // A voided file read leaves the warm pass standing, whichever read was planned.
        await Assert.That(WarmPath(survivor: SurvivorRead.FirstTouch, fileReadVoided: true))
            .StartsWith("warm lane, a first-touch survivor left warm whose file read failed");
        // A trusted kill or a requeue only names a verdict no read decided.
        await Assert.That(WarmPath(survivor: SurvivorRead.Unreached, trustedKill: true, requeued: true))
            .StartsWith("fresh worker, a survivor whose own code didn't run");
        await Assert.That(WarmPath(trustedKill: true, requeued: true))
            .IsEqualTo("warm lane, the kill the run history saw last run, by the same test");
    }
}
