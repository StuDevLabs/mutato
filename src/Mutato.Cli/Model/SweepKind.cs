namespace Mutato.Cli.Model;

/// <summary>Which pass a warm sweep is: the one that scores the run, or a recheck of some of its readings.</summary>
internal enum SweepKind
{
    /// <summary>The pass that scores the run.</summary>
    Scoring,
    /// <summary>The isolation audit: its own ledger, in the opposite order.</summary>
    Audit,
    /// <summary>Kills that named a snapshot file or a port in use, decided again with nothing else running.</summary>
    CollisionRecheck,
    /// <summary>Kills taken as read whose failure a fresh worker later failed to repeat for another mutant
    /// (<see cref="Coverage.SharedFailures{T}"/>), each decided again in a fresh worker.</summary>
    SharedFailureRecheck,
    /// <summary>Hard kills the scoring sweep held back as no verdict (<see cref="Verdicts.AloneRescore"/>), each read again
    /// on one lane once nothing else runs.</summary>
    AloneRescore,
    /// <summary>Kills by a test that also fails with no mutant active, each decided again in a fresh worker without
    /// it.</summary>
    UnstableTestRecheck
}
