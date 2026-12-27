namespace Mutato.Cli.Verdicts;

/// <summary>What the sweep and its passes ask of a reading: one worker run's answer, or null when the worker gave none.
/// No answer passes nothing and names no killer.</summary>
internal static class Readings
{
    extension(RunResult? run)
    {
        /// <summary>The run ended by itself, and each of the <paramref name="tests"/> it was asked for passed.</summary>
        public bool AllPassed(int tests) => run is { Failed: 0, Cancelled: false } r && !r.UnderRan(tests);

        /// <summary>The run ended by itself with no failure, whether or not every test it was asked for ran.</summary>
        public bool NothingFailed => run is { Failed: 0, Cancelled: false };

        /// <summary>The first test that failed, when the run ended by itself and the host named it.</summary>
        public string? Killer => run is { Failed: > 0, Cancelled: false } r ? r.KilledBy : null;

        /// <summary>The <c>Killer</c>, unless a deadline guard made it fail: running it again would only wait as long
        /// again.</summary>
        public string? AssertingKiller => run is { GuardKill: false } ? run.Killer : null;

        /// <summary>The <c>AssertingKiller</c>, when the worker is still there to run it again.</summary>
        public string? ReplayableKiller => run is { WorkerExiting: false } ? run.AssertingKiller : null;

        /// <summary>A test failed for what this very run did: not on an exception an earlier run left cached in the
        /// worker, and not on a deadline.</summary>
        public bool FailedByItself => run is { Failed: > 0, Cancelled: false, CarriedFrom: 0 } r && !r.IsDeadlineKill;

        /// <summary>A failure that is evidence wherever it was read: <c>FailedByItself</c>, and not on something
        /// another process may have caused (<see cref="Collisions"/>).</summary>
        public bool IsCleanKill => run is { Collision: null } && run.FailedByItself;
    }

    extension(RunResult run)
    {
        /// <summary>A kill a deadline guard ended rather than an assertion.</summary>
        public bool IsGuardKill => run is { Failed: > 0, Cancelled: false, GuardKill: true };

        /// <summary>A kill a deadline guard ended, or whose failure names <see cref="MutationTimeoutException"/>: a
        /// timeout by another name. The worker's mark covers the hosts whose failure text carries only the exception's
        /// message, and the text the rest.</summary>
        public bool IsDeadlineKill => run.IsGuardKill
            || (run is { Failed: > 0, Cancelled: false }
                && run.Detail?.Contains(nameof(MutationTimeoutException), StringComparison.Ordinal) == true);
    }
}
