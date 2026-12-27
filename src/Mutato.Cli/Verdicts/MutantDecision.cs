using Mutato.Cli.Model;

namespace Mutato.Cli.Verdicts;

/// <summary>Why a warm reading is left Pending for a cold full-suite run to decide, which also says which counter
/// the lane adds it to.</summary>
internal enum ColdReason
{
    /// <summary>A warm-first survivor: the context outside any test is replayed only by a cold run.</summary>
    WarmFirst,
    /// <summary>A fresh read of last run's kill that nothing vouched for.</summary>
    KillRecheck,
    /// <summary>An unreached survivor's fresh read that nothing vouched for.</summary>
    Unreached,
    /// <summary>A first-touch survivor's read with its file's tests that nothing vouched for.</summary>
    FirstTouchRead,
    /// <summary>An unreached survivor whose fresh read didn't run its point either.</summary>
    UnreachedFreshNever,
    /// <summary>A survivor read first in a fresh worker, whose point none of its tests ran.</summary>
    UnreachedFirstFresh,
    /// <summary>A warm kill whose test failed again with no mutant active, and that passed every covering test in a
    /// fresh worker.</summary>
    CleanReplay
}

/// <summary>The fresh reads that came before a warm verdict, as the lane ran them: whether one sends the mutant on to
/// a cold run, and which reads they were.</summary>
/// <param name="ToCold">A fresh read left nothing to vouch for its kill, or never ran an unreached point.</param>
/// <param name="UnreachedFirst">The mutant's first read was in a fresh worker, and none of its tests ran its point.</param>
/// <param name="UnreachedNever">An unreached survivor that goes cold because its point never ran.</param>
/// <param name="FirstTouch">The read of a first-touch survivor with its file's tests.</param>
/// <param name="Unreached">The fresh read of an unreached survivor.</param>
internal readonly record struct FreshReads(
    bool ToCold,
    bool UnreachedFirst = false,
    bool UnreachedNever = false,
    bool FirstTouch = false,
    bool Unreached = false)
{
    /// <summary>Which cold counter a mutant this sends on is added to.</summary>
    public ColdReason Cold =>
        UnreachedFirst ? ColdReason.UnreachedFirstFresh
            : UnreachedNever ? ColdReason.UnreachedFreshNever
                : FirstTouch ? ColdReason.FirstTouchRead
                    : Unreached ? ColdReason.Unreached : ColdReason.KillRecheck;
}

/// <summary>A warm lane's answered run of one mutant, with what the lane knows around it once its rechecks are done.</summary>
/// <param name="Result">The worker's answer to the deciding run.</param>
/// <param name="CoveringTests">How many tests that run was asked to run.</param>
/// <param name="Kind">Which sweep read it.</param>
/// <param name="WarmFirst">Routed warm first: a survivor waits for a cold run to replay what runs outside any test.</param>
/// <param name="Fresh">The fresh reads that came before.</param>
/// <param name="CleanReplayToCold">A warm kill whose test failed again with no mutant active and passed every covering
/// test in a fresh worker.</param>
/// <param name="Progress">The worker reports which test is running.</param>
/// <param name="Started">A test of the mutant's own run started.</param>
/// <param name="RequeuedBefore">This is the mutant's second reading, after a timeout withdrew its first.</param>
/// <param name="HeldBefore">The mutant is already held back for the alone pass.</param>
/// <param name="Contended">Other lanes can run beside this one.</param>
/// <param name="Path">Which path read it, for the verdict's reason.</param>
/// <param name="BudgetMs">The mutant's timeout budget.</param>
/// <param name="ElapsedMs">The wall time the lane spent on the mutant.</param>
/// <param name="TimeoutOverrun">How many whole times its tests' unmutated time the run ran, should it be a timeout.</param>
/// <param name="LeftOut">How many more tests cover it, left out because it survived them in an earlier run.</param>
internal sealed record WarmReading(
    RunResult Result,
    int CoveringTests,
    SweepKind Kind,
    bool WarmFirst,
    FreshReads Fresh,
    bool CleanReplayToCold,
    bool Progress,
    bool Started,
    bool RequeuedBefore,
    bool HeldBefore,
    bool Contended,
    string Path,
    int BudgetMs,
    long ElapsedMs,
    int TimeoutOverrun,
    int LeftOut = 0);

/// <summary>A warm lane's run of one mutant that the worker returned no answer to.</summary>
/// <param name="Kind">Which sweep read it.</param>
/// <param name="WarmFirst">Routed warm first.</param>
/// <param name="Fresh">The fresh reads that came before.</param>
/// <param name="Progress">The worker reports which test is running.</param>
/// <param name="Started">A test of the mutant's own run started.</param>
/// <param name="Contended">Other lanes can run beside this one.</param>
/// <param name="Path">Which path read it, for the verdict's reason.</param>
/// <param name="ElapsedMs">The wall time the lane spent on the mutant.</param>
internal sealed record UnansweredReading(
    SweepKind Kind,
    bool WarmFirst,
    FreshReads Fresh,
    bool Progress,
    bool Started,
    bool Contended,
    string Path,
    long ElapsedMs);

/// <summary>How a worker that returned no answer ended, as the lane measured it.</summary>
/// <param name="ExitCode">The worker's exit code; null while it still runs.</param>
/// <param name="Cause">Which of crash, silence or budget ended it, in words.</param>
/// <param name="Overrun">How many whole times its tests' unmutated time the limit that ended it allowed.</param>
/// <param name="Margin">What a busy machine had to slow the run by to end it so.</param>
internal readonly record struct HardKill(int? ExitCode, string Cause, int Overrun, int Margin)
{
    /// <summary>Whether a worker's exit code says something outside it ended it: a signal another process sends
    /// (SIGKILL, as a memory cap does, SIGTERM, SIGINT, SIGHUP: 128 + the signal on Unix), a kill on Windows (-1), or a
    /// code that couldn't be read.</summary>
    public static bool KilledFromOutside(int exitCode) =>
        exitCode is 128 + 9 or 128 + 15 or 128 + 2 or 128 + 1 or -1 or int.MinValue;
}

/// <summary>How a warm reading was settled.</summary>
internal enum Settled
{
    /// <summary>Pending for a cold full-suite run to decide (<see cref="Settlement.Cold"/>).</summary>
    ToCold,
    /// <summary>Alone, no test of its own ran a second time: unscored.</summary>
    NoTestTwice,
    /// <summary>Its covering tests under-ran twice: a conservative kill.</summary>
    UnderRan,
    /// <summary>A timeout or hard kill beside other lanes: Pending until the alone pass reads it again
    /// (<see cref="Settlement.HeldKill"/>).</summary>
    Held,
    /// <summary>Scored from the reading.</summary>
    Scored,
    /// <summary>The worker returned no answer: killed past its budget, or crashed.</summary>
    HardKilled
}

/// <summary>What the lane records for one warm reading, and what else it does about it.</summary>
/// <param name="Kind">How it was settled.</param>
/// <param name="Verdict">What the ledger records now: Pending for a mutant something else decides.</param>
/// <param name="Trace">The decision's name in the run trace.</param>
internal sealed record Settlement(Settled Kind, Verdict Verdict, string Trace)
{
    /// <summary>Which cold counter a <see cref="Settled.ToCold"/> mutant is added to.</summary>
    public ColdReason Cold
    {
        get; init;
    }

    /// <summary>The cold run's verdict is recorded in the history as cold.</summary>
    public bool ColdVerdict
    {
        get; init;
    }

    /// <summary>The kill a <see cref="Settled.Held"/> reading would have scored, which the alone pass decides.</summary>
    public Verdict HeldKill
    {
        get; init;
    }

    /// <summary>A held reading's overrun, which orders the alone pass.</summary>
    public int Margin
    {
        get; init;
    }

    /// <summary>A held hard kill ended before any test of the mutant's own started.</summary>
    public bool NoTest
    {
        get; init;
    }

    /// <summary>Another lane's mutant spun the CPU while a held reading ran.</summary>
    public bool Spun
    {
        get; init;
    }

    /// <summary>A scored kill that named a snapshot file or a port in use, which the collision recheck decides again.</summary>
    public bool CollisionKill
    {
        get; init;
    }

    /// <summary>Alone, the reading hung again.</summary>
    public bool Hung
    {
        get; init;
    }

    /// <summary>Counted as a cooperative timeout kill.</summary>
    public bool CountsTimeout
    {
        get; init;
    }

    /// <summary>Counted as a deadline guard's kill: a timeout by another name, scored as a failing test.</summary>
    public bool CountsGuardKill
    {
        get; init;
    }

    /// <summary>The timeout is withdrawn and the mutant read again once at the tail of the sweep.</summary>
    public bool Requeue
    {
        get; init;
    }
}

/// <summary>How a fresh read of last run's kill ended (<see cref="MutantDecision.FreshRead"/>).</summary>
internal enum FreshReadEnd : byte
{
    Passed,
    NamedKill,
    Unvouched,
}

/// <summary>
/// Turns a warm lane's readings into a verdict, with no I/O: the lane runs the worker and the rechecks, then asks this
/// what to record and what to do next.
/// </summary>
internal static class MutantDecision
{
    /// <summary>A kill a deadline guard ended rather than an assertion.</summary>
    public static bool IsGuardKill(RunResult r) => r is { Failed: > 0, Cancelled: false, GuardKill: true };

    /// <summary>A kill a deadline guard ended, or whose failure names <see cref="Mutato.MutationTimeoutException"/>:
    /// a timeout by another name.</summary>
    public static bool IsDeadlineKill(RunResult r) =>
        IsGuardKill(r) || r is { Cancelled: false, Failed: > 0 }
        && r.Detail?.Contains(nameof(MutationTimeoutException), StringComparison.Ordinal) == true;

    /// <summary>Whether a kill in the fresh read of a survivor the history saw killed last run stands: its
    /// failing test passed a clean replay in that worker with no mutant active, or passes alone twice in a new worker with
    /// no mutant active. A replay in the same worker can fail because the mutant built a cache there; a test that also
    /// fails alone fails whatever the mutant does (it needs a sibling's setup), so a cold full-suite run decides.</summary>
    public static bool KillRecheckStands(bool replayPassed, bool passesAloneUnmutated) =>
        replayPassed || passesAloneUnmutated;

    /// <summary>Whether a fresh read's named kill stands when the run aborts before the rest of its vetting runs: only
    /// with a clean replay that passed, and for a first-touch file read, only once its file's tests also passed
    /// in the read's order with no mutant active, since a passing replay doesn't rule out one test failing after
    /// another. Anything else is left Pending.</summary>
    public static bool KillStandsOnAbort(bool replayPassed, bool controlFails, bool fileRead, bool fileControlClean) =>
        replayPassed && !controlFails && (!fileRead || fileControlClean);

    /// <summary>How a fresh read of a survivor the history saw killed last run ended, for what decides it: it
    /// passed, so the survivor stands; a named test failed, which the clean replay or its vet then checks
    /// (<see cref="KillRecheckStands"/>); or anything else, with no test to check (a failure no test is named for, a
    /// timeout, covering tests that under-ran, a worker that answered nothing), so a cold full-suite run decides.
    /// </summary>
    public static FreshReadEnd FreshRead(bool answered, int failed, bool cancelled, bool underRan, bool killerNamed) =>
        !answered ? FreshReadEnd.Unvouched
            : failed == 0 && !cancelled ? (underRan ? FreshReadEnd.Unvouched : FreshReadEnd.Passed)
                : failed > 0 && !cancelled && killerNamed ? FreshReadEnd.NamedKill
                    : FreshReadEnd.Unvouched;

    /// <summary>Whether a reading with only a survivor's new and changed covering tests decides it. A clean pass of
    /// them does: it survived the others already. So does a kill whose test then passed with no mutant active
    /// (<paramref name="vouched"/>). Anything else can come of the tests left out rather than of the mutant (a test that
    /// needs what an earlier one sets up, a budget sized on the few), so all its covering tests are run
    /// instead.</summary>
    /// <param name="tests">How many tests the reading was asked to run.</param>
    /// <param name="toCold">The reading would go on to a cold run.</param>
    public static bool NarrowedStands(RunResult? res, int tests, bool toCold, bool vouched) =>
        !toCold && res is { Cancelled: false } r
        && (r.Failed > 0 ? vouched && !IsDeadlineKill(r) : !r.UnderRan(tests));

    /// <summary>Whether a warm timeout is withdrawn and re-run once later in the sweep: yes, the first time,
    /// unless a fresh read's timeout went on to a cold full-suite run, which decides it; a warm rerun as well would
    /// write a second verdict over the cold one's.</summary>
    public static bool RequeuesTimeout(bool cancelled, bool deferredCold, bool requeuedBefore) =>
        cancelled && !deferredCold && !requeuedBefore;

    /// <summary>Settles a run the worker returned no answer to. <paramref name="measure"/> reads how the worker ended,
    /// which waits on it, so it is asked only of a mutant not sent on to a cold run; <paramref name="besideSpin"/> is
    /// asked only of one that could be held.</summary>
    public static Settlement SettleUnanswered(UnansweredReading w, Func<HardKill> measure, Func<bool> besideSpin)
    {
        bool alone = w.Kind == SweepKind.AloneRescore;
        var pending = new Verdict(MutantStatus.Pending, w.ElapsedMs, null);
        if (w.Fresh.ToCold)
        {
            // The fresh read of last run's kill answered nothing: no test vouches for a kill, so the cold
            // full-suite run decides.
            return new Settlement(Settled.ToCold, pending, "kill-recheck-unvouched")
            {
                Cold = w.Fresh.FirstTouch ? ColdReason.FirstTouchRead
                    : w.Fresh.Unreached ? ColdReason.Unreached : ColdReason.KillRecheck,
                ColdVerdict = true
            };
        }

        var kill = measure();
        var killed = new Verdict(MutantStatus.Killed, w.ElapsedMs, "hard-killed past its budget",
            Reason: $"{w.Path}: hard-killed — the worker returned no verdict: {kill.Cause}", Overrun: kill.Overrun);
        if (w.Kind == SweepKind.Scoring && !w.WarmFirst && besideSpin() is var spun
            && AloneRescore.HoldsHardKill(kill.ExitCode, w.Progress, w.Started, w.Contended, spun))
        {
            // No verdict yet: read again alone once the sweep is over, which decides it.
            return new Settlement(Settled.Held, pending, "held-for-alone")
            {
                HeldKill = killed,
                Margin = kill.Margin,
                Spun = spun,
                NoTest = w.Progress && !w.Started
            };
        }

        if (alone && AloneRescore.NoTestAlone(kill.ExitCode, w.Progress, w.Started))
        {
            // Alone too, no test of its own started: nothing ran that could decide it, so it stays
            // unscored. Not a crash of the worker's own, which is the mutant's doing.
            return new Settlement(Settled.NoTestTwice,
                pending with
                {
                    Reason = $"{w.Path}: hard-killed before any of its tests started, beside other lanes and "
                    + "again alone; no test ran, so it is unscored"
                },
                "no-test-twice");
        }

        // Alone, hung again, or the worker crashed on its own: counted apart, and either confirms the kill.
        return new Settlement(Settled.HardKilled, killed, "hard-kill")
        {
            Hung = alone && AloneRescore.IsHang(kill.ExitCode)
        };
    }

    /// <summary>Settles an answered warm reading. <paramref name="besideSpin"/> asks whether another lane's mutant
    /// spun the CPU while this one ran; it is asked only of a timeout that could be held.</summary>
    public static Settlement Settle(WarmReading w, Func<bool> besideSpin)
    {
        var r = w.Result;
        bool alone = w.Kind == SweepKind.AloneRescore;
        bool deadlineKill = IsDeadlineKill(r);
        // Alone, an answer with no test of the mutant's own run is no verdict, as a hard kill before one is:
        // left unscored, never the under-run's or the timeout's Killed.
        bool noTestAlone = alone && AloneRescore.AnsweredNoTest(r, w.Progress, w.Started);
        var pending = new Verdict(MutantStatus.Pending, w.ElapsedMs, null);
        var settled = Decide();
        return settled with
        {
            // Alone, a cooperative timeout in a test or a deadline guard's kill is hung again.
            Hung = alone && (r.Cancelled || deadlineKill) && !noTestAlone,
            // A fresh read's timeout goes cold; a held one is counted when the alone pass reads it.
            CountsTimeout = r.Cancelled && !w.Fresh.ToCold && !noTestAlone && settled.Kind != Settled.Held,
            // Only once scored: a held one is counted when the alone pass reads it, or when it is scored as first read.
            CountsGuardKill = settled is { Kind: Settled.Scored, Verdict.DeadlineEnded: true },
            // Not a fresh read's timeout sent on to a cold run: that run decides it, and a warm rerun as well would
            // race it for the verdict. Nor one read alone, with nothing to move past, nor one held for that read.
            Requeue = !alone && !w.HeldBefore && settled.Kind != Settled.Held
                && RequeuesTimeout(r.Cancelled, w.Fresh.ToCold, w.RequeuedBefore)
        };

        Settlement Decide()
        {
            if (w.WarmFirst && !r.Cancelled && r.Failed == 0)
            {
                // Not a survivor yet: the context outside any test hasn't been replayed. Nor
                // does an under-run earn the conservative kill below, when a run that can
                // observe the answer is on offer. Pending until the cold run decides, so a
                // Ctrl-C leaves it unscored.
                return new Settlement(Settled.ToCold, pending, "warm-first") { Cold = ColdReason.WarmFirst };
            }

            if (w.Fresh.ToCold)
            {
                // Killed in the fresh read with nothing to vouch for the kill (its test fails alone with no mutant
                // active, or no test is named, or it timed out or under-ran): no evidence either way, so the cold
                // full-suite run decides, as it does a warm-first survivor's. So does an unreached survivor whose
                // point the fresh read didn't run either.
                return new Settlement(Settled.ToCold, pending,
                    w.Fresh.UnreachedNever ? "unreached-fresh-never" : "kill-recheck-control")
                {
                    Cold = w.Fresh.Cold,
                    ColdVerdict = true
                };
            }

            if (w.CleanReplayToCold)
            {
                // A warm kill whose test failed again with no mutant active, that passed every covering test in a
                // fresh worker: the whole suite decides whether the mutant's own build-up or a leftover failed it.
                // Recorded as a cold verdict, as a fresh read's unvouched kill is.
                return new Settlement(Settled.ToCold, pending, "clean-replay-cold")
                {
                    Cold = ColdReason.CleanReplay,
                    ColdVerdict = true
                };
            }

            if (noTestAlone)
            {
                return new Settlement(Settled.NoTestTwice,
                    pending with
                    {
                        Reason = $"{w.Path}: no test of its own ran, beside other lanes and again alone, so it is unscored"
                    },
                    "no-test-twice");
            }

            if (r.UnderRan(w.CoveringTests))
            {
                // Still short after the definitive re-run: the covering tests never ran, so
                // this is not a proven survivor. Score Killed — the conservative verdict this
                // codebase gives every warm run it cannot trust (broken pipe, stuck host), and
                // the same direction the cold path takes when a scoped run would exercise
                // nothing ("run nothing -> exit 0 -> false Survived"). Never a clean survivor.
                return new Settlement(Settled.UnderRan,
                    new Verdict(MutantStatus.Killed, w.ElapsedMs, "covering tests under-ran",
                        Reason: $"{w.Path}: covering tests under-ran — {r.Ran} of {w.CoveringTests} ran, twice"),
                    "under-ran");
            }

            var killed = new Verdict(MutantStatus.Killed, w.ElapsedMs,
                r.Cancelled ? "cooperative timeout" : null, r.Cancelled ? null : r.KilledBy,
                VerdictReason.Warm(w.Path, r, w.BudgetMs, w.LeftOut), r.Cancelled ? w.TimeoutOverrun : 0);
            if (w.Kind == SweepKind.Scoring && !w.WarmFirst && (r.Cancelled || deadlineKill)
                && besideSpin() is var spun
                && AloneRescore.HoldsTimeout(r.Cancelled, w.RequeuedBefore, w.Contended, spun,
                    noTestStarted: w.Progress && !w.Started))
            {
                // A cooperative timeout beside other lanes on its second reading, a deadline guard's kill beside
                // other lanes on its first, or either beside another lane's spin: a neighbour's mutant can do that,
                // so no verdict yet. Read again alone once the sweep is over.
                return new Settlement(Settled.Held, pending, "held-for-alone")
                {
                    HeldKill = killed with { DeadlineEnded = !r.Cancelled },
                    Margin = w.TimeoutOverrun,
                    Spun = spun
                };
            }

            var status = r.Failed > 0 || r.Cancelled ? MutantStatus.Killed : MutantStatus.Survived;
            return new Settlement(Settled.Scored,
                killed with { Status = status, DeadlineEnded = status == MutantStatus.Killed && deadlineKill },
                r.Cancelled ? "coop-timeout" : "res")
            {
                // A shared-failure recheck runs lanes side by side too, so its collision kills go to the same recheck.
                CollisionKill = w.Kind is SweepKind.Scoring or SweepKind.SharedFailureRecheck
                        or SweepKind.UnstableTestRecheck
                    && status == MutantStatus.Killed && r.Collision is not null
            };
        }
    }
}
