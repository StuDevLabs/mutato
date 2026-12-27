using Mutato.Cli.Model;

namespace Mutato.Cli.Verdicts;

/// <summary>
/// How a mutant's reading in a lane came about: which reads and re-decisions it went through on the way. The lane adds
/// to it as it goes, the rules that follow ask it whether a fresh worker decided the reading, and the report's
/// <c>statusReason</c> starts with it (<see cref="Describe"/>).
/// </summary>
/// <param name="Kind">The sweep that reads it.</param>
internal sealed record ReadingPath(SweepKind Kind)
{
    /// <summary>Nothing ran in the worker before the first reading, nor twice in it.</summary>
    public bool FirstInWorker
    {
        get; init;
    }

    /// <summary>The earlier mutant whose failure its first reading carried, which was re-decided; 0 for none.</summary>
    public int CarriedFrom
    {
        get; init;
    }

    /// <summary>The read its kill got a second time, in a fresh worker.</summary>
    public KillReread Reread
    {
        get; init;
    }

    /// <summary>The read its kill would have got a second time, had the first not been in a fresh worker already.
    /// </summary>
    public KillReread AlreadyFresh
    {
        get; init;
    }

    /// <summary>The fresh read it got as a survivor.</summary>
    public SurvivorRead Survivor
    {
        get; init;
    }

    /// <summary>That read's tests failed with no mutant active too: the warm pass stands.</summary>
    public bool FileReadVoided
    {
        get; init;
    }

    /// <summary>Its kill's test failed again with no mutant active, and it was re-decided in a fresh worker.</summary>
    public bool AfterFailedReplay
    {
        get; init;
    }

    /// <summary>A sibling test overstayed after its kill, and it was re-decided in a fresh worker.</summary>
    public bool AfterOverstay
    {
        get; init;
    }

    /// <summary>Its kill failed word for word as another mutant's did, and it was re-decided in a fresh worker.</summary>
    public bool AfterSharedFailure
    {
        get; init;
    }

    /// <summary>The worker it was to be read in ended before any of its tests started, and it was read in a fresh
    /// one.</summary>
    public bool AfterWorkerDied
    {
        get; init;
    }

    /// <summary>A kill the history saw last run by the same test, so it was read once.</summary>
    public bool TrustedKill
    {
        get; init;
    }

    /// <summary>Re-scored after a cooperative timeout.</summary>
    public bool Requeued
    {
        get; init;
    }

    /// <summary>It passed warm, and was read again in a fresh worker.</summary>
    public bool IsSurvivorRead => Survivor != SurvivorRead.None;

    /// <summary>The first readings, before any survivor's read, ended in a fresh worker: the first mutant in one, a
    /// carried failure, or a kill's second read.</summary>
    public bool DecidedFresh =>
        FirstInWorker || CarriedFrom > 0 || Reread != KillReread.None || AlreadyFresh != KillReread.None;

    /// <summary>The reading, whichever it was, ended in a fresh worker before any re-decision.</summary>
    public bool ReadFresh => DecidedFresh || IsSurvivorRead;

    /// <summary>The clean replay moved it to a fresh worker.</summary>
    public bool RedecidedByReplay => AfterFailedReplay || AfterOverstay;

    /// <summary>The path in words: the last re-decision, or else the read that decided it. A re-read or re-decided
    /// mutant says how, or one re-scored after a withdrawn timeout would read as a plain run.</summary>
    public string Describe()
    {
        if (AfterFailedReplay)
        {
            return "fresh worker, re-decided after its failing test failed again with no mutant active";
        }
        if (AfterOverstay)
        {
            return "fresh worker, re-decided after a sibling test overstayed following a failure";
        }
        if (AfterSharedFailure || Kind == SweepKind.SharedFailureRecheck)
        {
            return "fresh worker, re-decided after failing word for word as another mutant's kill did";
        }
        if (Kind == SweepKind.UnstableTestRecheck)
        {
            return VerdictReason.WithoutUnstableTest;
        }
        // A survivor's read after it decided the mutant, unless that read was voided.
        if (CarriedFrom > 0 && (!IsSurvivorRead || FileReadVoided))
        {
            return $"fresh worker, re-decided after a failure carried over from an earlier run of mutant #{CarriedFrom}";
        }

        return Reread switch
        {
            KillReread.WarmFirst => "fresh worker, a warm-first kill read a second time",
            KillReread.OffFlow => "fresh worker, a kill hit off its test's flow read a second time",
            KillReread.Survivor => "fresh worker, a kill of last run's survivor read a second time",
            _ when AlreadyFresh == KillReread.WarmFirst => "fresh worker, a warm-first kill",
            _ when AlreadyFresh == KillReread.OffFlow => "fresh worker, a kill hit off its test's flow",
            _ when AlreadyFresh == KillReread.Survivor => "fresh worker, a kill of last run's survivor",
            _ when FileReadVoided =>
                "warm lane, a first-touch survivor left warm whose file read failed with no mutant active too",
            _ => Survivor switch
            {
                SurvivorRead.FirstTouch =>
                    "fresh worker, a first-touch survivor left warm read a second time with its file's tests",
                SurvivorRead.Unreached =>
                    "fresh worker, a survivor whose own code didn't run in its warm run read a second time",
                SurvivorRead.LastRunKill => "fresh worker, a survivor of last run's kill read a second time",
                _ when TrustedKill => "warm lane, the kill the run history saw last run, by the same test",
                _ when Requeued => "warm lane, re-scored after a cooperative timeout",
                _ => Kind switch
                {
                    SweepKind.CollisionRecheck => "warm lane, re-decided alone after failing on something test processes share",
                    SweepKind.AloneRescore =>
                        "warm lane, re-scored alone after a timeout kill beside other lanes or before any test started",
                    _ when AfterWorkerDied =>
                        "fresh worker, read again after its worker died before any of its tests ran",
                    _ => "warm lane",
                },
            },
        };
    }
}
