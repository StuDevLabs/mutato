using Mutato.Cli.Model;

namespace Mutato.Cli.Verdicts;

/// <summary>What the clean replay does with a reading.</summary>
internal enum ReplayStep : byte
{
    /// <summary>Not a kill it can check, or one its fresh worker already decided and is leaving.</summary>
    None,
    /// <summary>The history saw this very kill last run, by the same test, so it is taken as read.</summary>
    Trusted,
    /// <summary>The worker is leaving, since a sibling test overstayed: read it again in a fresh one, its killer first.
    /// </summary>
    MoveFirst,
    /// <summary>Run its killer again in the same worker, with no mutant active.</summary>
    Replay,
}

/// <summary>What the reading in the fresh worker the clean replay moved a kill to says of it.</summary>
internal enum AfterReplay : byte
{
    /// <summary>The verdict stands as read.</summary>
    Stands,
    /// <summary>Every covering test passed there, which an earlier mutant's leftovers in the warm worker explain, and so
    /// does something the mutant itself builds up a little on every run, as a pooled dictionary that is never cleared
    /// does: only the whole suite tells the two apart.</summary>
    InDoubt,
    /// <summary>Killed again where nothing ran before it. Its killer is replayed once more: a failure now is the
    /// mutant's own doing, and the worker goes before the next mutant inherits it.</summary>
    ReplayAgain,
}

/// <summary>What the check of a failure another mutant's kill had word for word does with a reading.</summary>
internal enum SharedStep : byte
{
    /// <summary>Not its to check: read a second time already, or by a rule of its own.</summary>
    None,
    /// <summary>A fresh worker read it, which vouches for the failure.</summary>
    Vouch,
    /// <summary>Compare the failure with those of the kills before it.</summary>
    Compare,
}

/// <summary>What it takes to trust a warm kill, decided from the reading and how it came about. The lane runs what this
/// asks for.</summary>
internal static class KillTrust
{
    /// <summary>Whether a kill's failing test runs again with no mutant active. A pass means the test needed the mutant
    /// to fail. A failure on a first warm reading means something this worker holds fails it whatever the mutant does,
    /// usually an object built and cached while an earlier mutant was active, which then fails every later mutant's run
    /// of that test. Neither the message nor the killer tells such a kill apart; only a run with no mutant does, so the
    /// mutant is decided again in a fresh worker. A kill read in a fresh worker stands either way, but a failed replay
    /// means the mutant itself left that worker failing its killer.</summary>
    /// <param name="replayable">Whether the test's replay can speak for a worker.</param>
    public static ReplayStep Replay(
        RunResult? run,
        ReadingPath path,
        MutantPriors priors,
        Func<string, bool> replayable)
    {
        if (path.Kind != SweepKind.Scoring || run.AssertingKiller is not { } killer || !replayable(killer))
        {
            return ReplayStep.None;
        }

        return !path.ReadFresh && (path.TrustedKill || priors.SawKillBy(killer)) ? ReplayStep.Trusted
            : run is not { WorkerExiting: true } ? ReplayStep.Replay
                : path.ReadFresh ? ReplayStep.None
                    : ReplayStep.MoveFirst;
    }

    /// <summary>What <paramref name="run"/>, in the fresh worker a kill was moved to, says of it.</summary>
    public static AfterReplay After(RunResult? run, int tests) =>
        run.AllPassed(tests) ? AfterReplay.InDoubt
            : run.ReplayableKiller is not null ? AfterReplay.ReplayAgain
                : AfterReplay.Stands;

    /// <summary>What the shared-failure check does with a kill. Usually a test covers both mutants and fails alike, but
    /// the failure can be a line from an earlier run's teardown in the same worker, written into a console a test was
    /// capturing, which neither the carried-exception watch nor the clean replay sees.</summary>
    /// <param name="poisoned">The clean replay already found the worker failing the test with no mutant active.</param>
    public static SharedStep Shared(ReadingPath path, bool poisoned) =>
        // A survivor's fresh read has a vet of its own to pass, which may yet find the failure isn't the mutant's.
        path.IsSurvivorRead ? SharedStep.None
            : path.DecidedFresh || path.RedecidedByReplay ? SharedStep.Vouch
                : path.TrustedKill || poisoned ? SharedStep.None
                    : SharedStep.Compare;
}
