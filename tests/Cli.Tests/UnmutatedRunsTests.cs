using Mutato.Cli;
using Mutato.Cli.Sweep;
using Mutato.Cli.Verdicts;

namespace Cli.Tests;

/// <summary>Which tests are unstable (<see cref="UnmutatedRuns"/>): both outcomes from the same start, alone in a
/// worker no mutant ran in.</summary>
public class UnmutatedRunsTests
{
    [Test]
    public async Task A_test_is_unstable_once_it_has_both_passed_and_failed_alone()
    {
        var runs = new UnmutatedRuns();
        runs.Record("live", passed: true, null);
        await Assert.That(runs.IsUnstable("live")).IsFalse();
        runs.Record("live", passed: false, "live — 429");
        await Assert.That(runs.IsUnstable("live")).IsTrue();

        // One that never passed alone may need what a sibling sets up.
        runs.Record("needs a sibling", passed: false, "null");
        await Assert.That(runs.IsUnstable("needs a sibling")).IsFalse();
        await Assert.That(runs.Unstable()).IsEquivalentTo(["live"]);

        // The whole suite passed with it before the sweep, and now doesn't.
        runs.FailedInSuite("needs a sibling", "needs a sibling — 429");
        await Assert.That(runs.IsUnstable("needs a sibling")).IsTrue();
        await Assert.That(runs.FailedTheSameWay("needs a sibling", "warm lane: needs a sibling — 429")).IsTrue();
        await Assert.That(runs.IsUnstable("never run")).IsFalse();
    }

    [Test]
    public async Task A_test_that_passes_is_tried_again_a_few_times_and_one_that_failed_is_not()
    {
        var runs = new UnmutatedRuns();
        for (var i = 0; i < 5; i++)
        {
            await Assert.That(runs.TryAgain("t")).IsTrue();
            runs.Record("t", passed: true, null);
        }
        await Assert.That(runs.TryAgain("t")).IsFalse();

        runs.Record("u", passed: false, "no");
        await Assert.That(runs.TryAgain("u")).IsFalse();
    }

    [Test]
    public async Task A_test_no_worker_was_left_to_ask_stays_unasked_until_it_fails_alone()
    {
        var runs = new UnmutatedRuns();
        runs.LeaveUnasked("t");
        await Assert.That(runs.Unasked()).IsEquivalentTo(["t"]);

        // One pass leaves open whether it always does.
        runs.Record("t", passed: true, null);
        await Assert.That(runs.Unasked()).IsEquivalentTo(["t"]);

        runs.Record("t", passed: false, "t — 429");
        await Assert.That(runs.Unasked()).IsEmpty();
    }

    [Test]
    public async Task A_kill_counts_as_the_tests_own_failure_only_when_it_quotes_one()
    {
        var runs = new UnmutatedRuns();
        runs.Record("live", passed: false, "live — 429");

        await Assert.That(runs.FailedTheSameWay("live", "warm lane: live — 429")).IsTrue();
        await Assert.That(runs.FailedTheSameWay("live", "warm lane: live — expected 3, got 4")).IsFalse();
        await Assert.That(runs.FailedTheSameWay("other", "warm lane: live — 429")).IsFalse();

        // Nothing to compare: a failure without a message may be the same one.
        runs.Record("silent", passed: false, null);
        await Assert.That(runs.FailedTheSameWay("silent", "warm lane: silent failed without a message")).IsTrue();
    }

    [Test]
    public async Task A_failure_puts_in_doubt_the_kills_of_its_class_that_say_the_same()
    {
        static string? ClassOf(string uid) => uid.Contains('.') ? uid[..uid.IndexOf('.')] : null;

        const string Refused = "HttpException : 429 (Too Many Requests): GET ";
        var runs = new UnmutatedRuns();
        runs.Record("Live.get", passed: true, null);
        runs.Record("Live.get", passed: false, $"get — {Refused}https://example.org/get ¶    at Live.get()");
        // Only its replays failed, where a mutant may have poisoned the worker.
        runs.ReplayFailed("Live.teapot", "teapot — Expected: 418 ¶ But was: 429");
        runs.ReplayFailed("Cache.read", "read — Expected: 1 ¶ But was: 2");
        var doubts = runs.Doubts(ClassOf);

        await Assert.That(doubts("Live.get", $"warm lane: get — {Refused}https://example.org/get")).IsTrue();
        await Assert.That(doubts("Live.cookies", $"warm lane: cookies — {Refused}https://example.org/cookies?a=1"))
            .IsTrue().Because("another test of the class, another address");
        await Assert.That(doubts("Live.teapot", "warm lane: teapot — Expected: 418 ¶ But was: 429")).IsTrue();
        await Assert.That(doubts("Live.teapot", "warm lane: teapot — Expected: 418 ¶ But was: 200")).IsFalse();
        await Assert.That(doubts("Fake.get", $"warm lane: get — {Refused}https://example.org/get")).IsFalse();
        await Assert.That(doubts("Cache.read", "warm lane: read — Expected: 1 ¶ But was: 2")).IsFalse()
            .Because("no test of its class is unstable, so its worker was poisoned");
    }

    [Test]
    public async Task A_failure_that_names_a_snapshot_file_says_nothing()
    {
        var runs = new UnmutatedRuns();
        var collided = new RunResult(0, 0, 1, false, "t", "t — differs", Collision: "T.received.txt");
        runs.Record("t", passed: true, null);
        runs.Record("t", collided);
        runs.ReplayFailed("t", collided);

        await Assert.That(runs.IsUnstable("t")).IsFalse();
        await Assert.That(runs.Doubts(_ => "T")("t", "warm lane: t — differs")).IsFalse();
    }

    [Test]
    public async Task A_test_that_fails_the_second_pass_is_unstable()
    {
        var runs = new UnmutatedRuns();
        runs.SecondPassFailed(
            ["get — 429", "a — b — 429", "twice — 429", "unknown — 429", "c — d — 429"],
            ["1", "2", "3", "4", "5", "6"],
            uid => uid switch
            {
                "1" => "N.Live.get",
                "2" => "a — b",
                "3" => "N.A.twice",
                "4" => "N.B.twice",
                "5" => "c",
                _ => "c — d",
            });

        // "twice" and "c — d" could each be either of two tests.
        await Assert.That(runs.Unstable()).IsEquivalentTo(["1", "2"]);
        await Assert.That(runs.FailedTheSameWay("1", "warm lane: get — 429")).IsTrue();
    }

    [Test]
    public async Task The_tally_says_what_became_of_every_kill()
    {
        var t = new UnstableTally(["A.x", "A.y"], ["A"], Kills: 10, KilledByOthers: 4, Survived: 3, Unconfirmed: 2);
        await Assert.That(t.Outcome).IsEqualTo(
            "4 killed by another test too, 1 confirmed, 3 survived, 2 left unconfirmed");
        await Assert.That(t.Exclude).IsEqualTo("--exclude-test-class A");
        await Assert.That(t.Named(1)).IsEqualTo("A.x, and 1 more");

        var both = t.Plus(new UnstableTally(["B.z"], ["A", "B"], 1, 1, 0, 0));
        await Assert.That(both.Exclude).IsEqualTo("--exclude-test-class A,B");
        await Assert.That((both.Kills, both.KilledByOthers, both.Unconfirmed)).IsEqualTo((11, 5, 2));
    }

    [Test]
    public async Task The_unconfirmed_note_names_the_cause()
    {
        await Assert.That(RunOutcome.UnconfirmedNote(3)).Contains("by the alone pass");
        await Assert.That(RunOutcome.UnconfirmedNote(3, unstable: 3)).IsEqualTo(
            "3 kills left unconfirmed because only a test that also fails with no mutant active made them");
        await Assert.That(RunOutcome.UnconfirmedNote(3, unstable: 1)).Contains("(2 by the alone pass")
            .And.Contains("1 because only a test");
    }
}
