using Mutato.Cli;

namespace Cli.Tests;

/// <summary>The rules behind a warm kill's second look, one table each. What a lane does with them is in
/// <c>Scenarios/KillTrustTests</c>.</summary>
public class KillTrustRulesTests
{
    private static readonly RunResult Kill = new(1, 0, 1, Cancelled: false, KilledBy: "T.Kills");
    private static readonly RunResult Pass = new(1, 2, 0, Cancelled: false);
    private static readonly ReadingPath Warm = new(SweepKind.Scoring);
    private static readonly ReadingPath Fresh = Warm with { FirstInWorker = true };
    private static readonly MutantPriors Seen = new() { KillSeenBefore = true, KnownKillers = ["T.Kills"] };

    private static ReplayStep Replay(RunResult? run, ReadingPath? path = null, MutantPriors priors = default,
        bool replayable = true) => KillTrust.Replay(run, path ?? Warm, priors, _ => replayable);

    [Test]
    public async Task A_named_kill_of_the_scoring_sweep_is_replayed()
    {
        await Assert.That(Replay(Kill)).IsEqualTo(ReplayStep.Replay);
        await Assert.That(Replay(Kill, Fresh)).IsEqualTo(ReplayStep.Replay);

        await Assert.That(Replay(Kill, new ReadingPath(SweepKind.Audit))).IsEqualTo(ReplayStep.None);
        await Assert.That(Replay(Kill, replayable: false)).IsEqualTo(ReplayStep.None);
        await Assert.That(Replay(Kill with { GuardKill = true })).IsEqualTo(ReplayStep.None);
        await Assert.That(Replay(Kill with { KilledBy = null })).IsEqualTo(ReplayStep.None);
        await Assert.That(Replay(Pass)).IsEqualTo(ReplayStep.None);
        await Assert.That(Replay(null)).IsEqualTo(ReplayStep.None);
    }

    [Test]
    public async Task A_kill_the_history_saw_is_taken_as_read_unless_a_fresh_worker_gave_it()
    {
        await Assert.That(Replay(Kill, priors: Seen)).IsEqualTo(ReplayStep.Trusted);
        await Assert.That(Replay(Kill, Warm with { TrustedKill = true })).IsEqualTo(ReplayStep.Trusted);
        await Assert.That(Replay(Kill with { KilledBy = "T.Other" }, priors: Seen)).IsEqualTo(ReplayStep.Replay);
        await Assert.That(Replay(Kill, Fresh, Seen)).IsEqualTo(ReplayStep.Replay);
    }

    [Test]
    public async Task A_worker_that_is_leaving_replays_nothing()
    {
        var leaving = Kill with { WorkerExiting = true };

        await Assert.That(Replay(leaving)).IsEqualTo(ReplayStep.MoveFirst);
        await Assert.That(Replay(leaving, Fresh)).IsEqualTo(ReplayStep.None);
        await Assert.That(Replay(leaving, Warm with { Survivor = SurvivorRead.Unreached })).IsEqualTo(ReplayStep.None);
    }

    [Test]
    public async Task Passing_everything_after_a_failed_replay_leaves_the_kill_in_doubt()
    {
        await Assert.That(KillTrust.After(Pass, tests: 2)).IsEqualTo(AfterReplay.InDoubt);
        await Assert.That(KillTrust.After(Kill, tests: 2)).IsEqualTo(AfterReplay.ReplayAgain);
        await Assert.That(KillTrust.After(Pass, tests: 3)).IsEqualTo(AfterReplay.Stands);
        await Assert.That(KillTrust.After(Kill with { Cancelled = true }, tests: 2)).IsEqualTo(AfterReplay.Stands);
        await Assert.That(KillTrust.After(null, tests: 2)).IsEqualTo(AfterReplay.Stands);
    }

    [Test]
    public async Task A_shared_failure_is_vouched_for_by_a_fresh_reading_and_compared_on_a_first_one()
    {
        await Assert.That(KillTrust.Shared(Warm, poisoned: false)).IsEqualTo(SharedStep.Compare);

        await Assert.That(KillTrust.Shared(Fresh, poisoned: true)).IsEqualTo(SharedStep.Vouch);
        await Assert.That(KillTrust.Shared(Warm with { AfterFailedReplay = true }, poisoned: false))
            .IsEqualTo(SharedStep.Vouch);
        await Assert.That(KillTrust.Shared(Warm with { AfterOverstay = true }, poisoned: false))
            .IsEqualTo(SharedStep.Vouch);

        await Assert.That(KillTrust.Shared(Warm, poisoned: true)).IsEqualTo(SharedStep.None);
        await Assert.That(KillTrust.Shared(Warm with { TrustedKill = true }, poisoned: false)).IsEqualTo(
            SharedStep.None);
        await Assert.That(KillTrust.Shared(Warm with { Survivor = SurvivorRead.LastRunKill }, poisoned: false))
            .IsEqualTo(SharedStep.None);
        await Assert.That(KillTrust.Shared(Fresh with { Survivor = SurvivorRead.FirstTouch }, poisoned: false))
            .IsEqualTo(SharedStep.None);
    }
}
