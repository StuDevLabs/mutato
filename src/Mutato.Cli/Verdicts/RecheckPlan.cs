using Mutato.Cli.Model;

namespace Mutato.Cli.Verdicts;

/// <summary>What the run history and the sweep's routing say about one mutant before it is read.</summary>
/// <param name="WarmFirst">Routed warm-first: a cold run answers for it if its warm kill doesn't repeat.</param>
/// <param name="RereadKill">It was hit off its test's flow, so a kill of it can be read again in a fresh worker
/// (<see cref="RereadsKillBy"/>).</param>
/// <param name="TypeInitFirst">Its type-initialization code is what the warm-first route reads.</param>
/// <param name="TrustedKill">Its routing reads a kill twice, but one by a test in <paramref name="KnownKillers"/> was
/// seen before and stands as read.</param>
/// <param name="KnownKillers">The tests that killed it before, or null.</param>
/// <param name="SurvivedLastRun">Last run saw it survive, under the same code and tests.</param>
/// <param name="KilledLastRun">Last run saw it killed, under the same code and tests.</param>
/// <param name="FirstTouchLeftWarm">A first-touch mutant the scan left warm over its reroute budget.</param>
/// <param name="KillSeenBefore">Last run saw it killed by a test in <paramref name="KnownKillers"/>, under the same code,
/// tests and engine: a repeat needs no clean replay.</param>
/// <param name="OffFlowTests">The tests that reached it only off their own flow, when <paramref name="RereadKill"/>; null
/// when that isn't known.</param>
internal readonly record struct MutantPriors(
    bool WarmFirst = false,
    bool RereadKill = false,
    bool TypeInitFirst = false,
    bool TrustedKill = false,
    string[]? KnownKillers = null,
    bool SurvivedLastRun = false,
    bool KilledLastRun = false,
    bool FirstTouchLeftWarm = false,
    bool KillSeenBefore = false,
    string[]? OffFlowTests = null)
{
    /// <summary>Whether <paramref name="test"/> killed it before, in a kill that needs no second read.</summary>
    public bool TrustsKillBy(string test) => TrustedKill && IsKnownKiller(test);

    /// <summary>Whether last run saw this very kill, so <paramref name="test"/> needs no clean replay.</summary>
    public bool SawKillBy(string test) => KillSeenBefore && IsKnownKiller(test);

    /// <summary>Whether a kill by <paramref name="test"/> (null: it named none) is read again for an off-flow hit. A
    /// test that reached the mutant on its own flow kills it as any warm test does. One that didn't may have failed for
    /// work an earlier test left running, and a kill that names no test can't say which it was.</summary>
    public bool RereadsKillBy(string? test) =>
        RereadKill && (test is null || OffFlowTests is null || Array.IndexOf(OffFlowTests, test) >= 0);

    /// <summary>Whether that holds whichever of its <paramref name="covering"/> tests kills it.</summary>
    public bool RereadsAnyKill(int covering) => RereadKill && (OffFlowTests is null || OffFlowTests.Length >= covering);

    private bool IsKnownKiller(string test) => KnownKillers is { } known && Array.IndexOf(known, test) >= 0;
}

/// <summary>The fresh-worker read a first reading's kill gets, if any. At most one applies.</summary>
internal enum KillReread : byte
{
    None,
    /// <summary>A warm-first mutant's kill stands only if it repeats where nothing ran before it. Its alternative is a
    /// cold run that answers for itself, so nothing forces keeping a reading an earlier mutant may have caused: these
    /// mutants sit in pooled and teardown state, where a lane's leftovers show most. A hard kill is read again too: its
    /// worker is gone either way, and the cold run costs a whole suite.</summary>
    WarmFirst,
    /// <summary>A kill by a test that reached the mutant only off its own flow is read again.</summary>
    OffFlow,
    /// <summary>A kill of last run's survivor is read again: a lane's leftovers can fail whichever test runs next, and
    /// recorded, such a kill flips the mutant.</summary>
    Survivor,
}

/// <summary>Which fresh read a warm survivor gets, if any.</summary>
internal enum SurvivorRead : byte
{
    None,
    /// <summary>Last run saw it killed, under the same code and tests: a cache an earlier mutant filled in this worker
    /// can hide what it changes, which a second unmutated pass doesn't always see.</summary>
    LastRunKill,
    /// <summary>Its own point didn't run while it was active, in some or all of its passing tests: the worker holds
    /// what that code builds (a pattern cache, a table filled on first use) from an earlier mutant's run, so those passes
    /// tested nothing. The first-touch scan finds code that runs once per process; this finds a cache keyed on input,
    /// and a suite the scan stands down on. First-touch mutants left warm are left to their own read.</summary>
    Unreached,
    /// <summary>A first-touch mutant the scan left warm over its reroute budget: the warm worker held what its code
    /// builds before it was active. It is read with every test covering a warm mutant in its file, since its own
    /// covering tests are whichever filled the cache first. A survivor there stays unverified: an order-dependent
    /// suite passes a subset in a fresh worker that the whole suite would fail.</summary>
    FirstTouch,
}

/// <summary>A warm survivor's fresh read, as <see cref="RecheckPlan.ForSurvivor"/> plans it.</summary>
/// <param name="Read">Which read, or none.</param>
/// <param name="FileTests">The tests the read runs instead of its own, when it runs its file's (a first-touch
/// mutant); null when it runs its own.</param>
/// <param name="UnreachedFirstFresh">Read first in a fresh worker, and its point ran in none of its tests: nothing
/// was cached to answer for it, so a cold full-suite run decides.</param>
/// <param name="Unread">A pass that tested nothing and that no read will check: kept out of the history.</param>
/// <param name="FirstTouchShelved">A first-touch survivor skipped because its file's earlier reads yielded no kills.</param>
internal readonly record struct SurvivorPlan(
    SurvivorRead Read,
    string[]? FileTests,
    bool UnreachedFirstFresh,
    bool Unread,
    bool FirstTouchShelved = false)
{
    /// <summary>The read runs the file's tests rather than the mutant's own.</summary>
    public bool FileRead => FileTests is not null;
}

/// <summary>
/// Which rechecks a warm reading gets, decided from the reading and the mutant's priors. The lane runs them: a kill's
/// re-read first (<see cref="ForKill"/>), then, on what that leaves, a survivor's fresh read (<see cref="ForSurvivor"/>).
/// A reading carried over from an earlier mutant's failure was re-decided in a fresh worker already: a kill there
/// stands, and a survivor is planned as one first read there.
/// </summary>
internal static class RecheckPlan
{
    /// <summary>Whether a reading failed on an exception first thrown in an earlier run in its worker: the reading is
    /// that run's, and the mutant is re-decided in a fresh worker.</summary>
    public static bool IsCarried(RunResult? res) => res is { CarriedFrom: > 0 } c && (c.Failed > 0 || c.Cancelled);

    /// <summary>Whether a reading is a kill the history saw before, by the same test: a second read would only repeat
    /// it.</summary>
    public static bool SeenBefore(RunResult? res, MutantPriors p) =>
        res.Killer is { } by && p.TrustsKillBy(by);

    /// <summary>The fresh-worker read a reading that isn't a clean pass (a kill, a timeout, no answer) gets.
    /// <paramref name="ranFresh"/> is whether the retained reading already ran first in a fresh worker, where nothing
    /// ran before it.</summary>
    public static KillReread ForKill(RunResult? res, MutantPriors p, bool carried, bool ranFresh, bool aborting)
    {
        if (carried || ranFresh || aborting || res.NothingFailed)
        {
            return KillReread.None;
        }

        var seen = SeenBefore(res, p);
        return p.WarmFirst && !p.TypeInitFirst && !seen ? KillReread.WarmFirst
            : p.RereadsKillBy(res.Killer) && !seen ? KillReread.OffFlow
                : p.SurvivedLastRun ? KillReread.Survivor
                    : KillReread.None;
    }

    /// <summary>Plans a kill's fresh-worker re-read: <c>Reread</c> when another worker is still needed, or
    /// <c>AlreadyFresh</c> when <paramref name="ranFresh"/> already satisfied that rule on the retained reading
    /// (false after any same-worker retry).</summary>
    public static (KillReread Reread, KillReread AlreadyFresh) PlanKill(RunResult? res, MutantPriors p, bool carried,
        bool ranFresh, bool aborting)
    {
        var needed = ForKill(res, p, carried, ranFresh: false, aborting);
        return ranFresh ? (KillReread.None, needed) : (needed, KillReread.None);
    }

    /// <summary>The fresh read a warm survivor gets: <paramref name="res"/> is the reading after any kill re-read,
    /// <paramref name="ranFresh"/> whether the mutant's first read was in a fresh worker.</summary>
    /// <param name="checksReadings">Whether the sweep checks if the mutant's own code ran.</param>
    /// <param name="ownTests">The tests covering the mutant.</param>
    /// <param name="fileTests">The tests covering a warm mutant in its file, asked only for a first-touch mutant.</param>
    /// <param name="firstTouchShelved">Whether first-touch reads are shelved for the mutant's file.</param>
    public static SurvivorPlan ForSurvivor(RunResult? res, int coveringTests, MutantPriors p, bool checksReadings,
        bool carried, bool ranFresh, bool aborting, bool unreachedRecheckOn, bool firstTouchReadOn, string[] ownTests,
        Func<string[]> fileTests, bool firstTouchShelved = false)
    {
        var none = new SurvivorPlan(SurvivorRead.None, null, false, false);
        if (p.WarmFirst || !res.AllPassed(coveringTests) || res is not { } pass)
        {
            return none;
        }

        ranFresh |= carried;
        var lastRunKill = p.KilledLastRun && !aborting && !carried;
        if (checksReadings && !p.FirstTouchLeftWarm && !lastRunKill)
        {
            if (!ranFresh && pass.Reach.UnreachedTests != 0)
            {
                return unreachedRecheckOn && !aborting
                    ? none with { Read = SurvivorRead.Unreached }
                    : none with { Unread = true };
            }

            if (ranFresh && unreachedRecheckOn && !aborting && pass.Reach.NeverRan)
            {
                return none with { UnreachedFirstFresh = true };
            }
        }

        if (checksReadings && p.FirstTouchLeftWarm)
        {
            if (!firstTouchReadOn || aborting)
            {
                return lastRunKill ? none with { Read = SurvivorRead.LastRunKill } : none with { Unread = true };
            }

            if (lastRunKill)
            {
                return new SurvivorPlan(SurvivorRead.LastRunKill, fileTests(), false, false);
            }

            if (firstTouchShelved)
            {
                return none with { Unread = true, FirstTouchShelved = true };
            }

            var file = fileTests();
            // A mutant already decided in a fresh worker gains nothing from the same tests there again, in the same
            // order (an order-dependent suite can tell two orders apart).
            return !ranFresh || !file.SequenceEqual(ownTests, StringComparer.Ordinal)
                ? new SurvivorPlan(SurvivorRead.FirstTouch, file, false, false)
                : none;
        }

        return lastRunKill ? none with { Read = SurvivorRead.LastRunKill } : none;
    }
}
