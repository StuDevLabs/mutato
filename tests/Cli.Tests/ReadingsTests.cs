using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

public class ReadingsTests
{
    private static readonly RunResult Failed = new(
        1,
        0,
        1,
        Cancelled: false,
        KilledBy: "T.Kills",
        Detail: "Expected 1");

    // Each reading, the questions it names its test to, and whether the failure is evidence.
    private static readonly (string What, RunResult? Run, string Names, bool ByItself, bool Clean)[] Runs =
    [
        ("an assertion", Failed, "killer asserting replayable", true, true),
        ("one whose worker is leaving", Failed with { WorkerExiting = true }, "killer asserting", true, true),
        ("a deadline guard's", Failed with { GuardKill = true }, "killer", false, false),
        ("a deadline only its message names", Failed with { Detail = $"{nameof(MutationTimeoutException)}: waited" },
            "killer asserting replayable", false, false),
        ("one carried from an earlier run", Failed with
        {
            CarriedFrom = 7
        }, "killer asserting replayable", false, false),
        ("a snapshot file's", Failed with { SnapshotFile = "a.txt" }, "killer asserting replayable", true, false),
        ("one no test is named for", Failed with { KilledBy = null }, "", true, true),
        ("a timeout", Failed with { Cancelled = true }, "", false, false),
        ("a pass", new RunResult(1, 1, 0, Cancelled: false), "", false, false),
        ("no answer", null, "", false, false),
    ];

    [Test]
    public async Task A_failure_names_its_test_and_says_what_it_is_worth()
    {
        foreach (var (what, run, names, byItself, clean) in Runs)
        {
            var named = new[]
            {
                (run.Killer, "killer"),
                (run.AssertingKiller, "asserting"),
                (run.ReplayableKiller, "replayable")
            }.Where(x => x.Item1 == "T.Kills").Select(x => x.Item2);

            await Assert.That(string.Join(' ', named)).IsEqualTo(names).Because(what);
            await Assert.That((run.FailedByItself, run.IsCleanKill)).IsEqualTo((byItself, clean)).Because(what);
        }
    }

    [Test]
    public async Task Only_a_run_that_accounts_for_every_test_passed_them_all()
    {
        RunResult? two = new RunResult(1, 2, 0, Cancelled: false);

        await Assert.That((two.AllPassed(2), two.NothingFailed)).IsEqualTo((true, true));
        await Assert.That((two.AllPassed(3), two.NothingFailed)).IsEqualTo((false, true));
        RunResult? none = null;
        await Assert.That((none.AllPassed(0), none.NothingFailed)).IsEqualTo((false, false));
    }
}
