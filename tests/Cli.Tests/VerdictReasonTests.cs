using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The report's statusReason line (#467): which path decided a verdict and on what evidence, so a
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
}
