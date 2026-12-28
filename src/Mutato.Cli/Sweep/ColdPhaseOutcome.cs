using System.Collections.Concurrent;

namespace Mutato.Cli.Sweep;

/// <summary>Cold kills that were INFERRED from a run that never finished rather than observed as
/// a test failure. Reported separately: both score Killed, but "it hung" and "a test failed" are
/// different facts and the tail is unreadable when they look the same. Counters are private —
/// callers increment through the methods and read the totals.</summary>
internal sealed class ColdPhaseOutcome
{
    private int stalled, deadline, bailRechecks, countConfirmed;
    public int Stalled => stalled;
    public int Deadline => deadline;
    /// <summary>Apparent survivors from a fail-fast cold run that were re-run without it, because
    /// a green exit alone doesn't show that every test ran (see the confirmation in the cold phase).</summary>
    public int BailRechecks => bailRechecks;
    /// <summary>Why each of <see cref="BailRechecks"/> ran: <see cref="ColdOutput.WhyRerun"/>, by count.</summary>
    public readonly ConcurrentDictionary<string, int> BailRecheckReasons = new();
    /// <summary>Green fail-fast cold runs whose summary showed the whole suite passed, so they
    /// needed no re-run.</summary>
    public int CountConfirmed => countConfirmed;
    /// <summary>Cold kills whose failure named a snapshot file or a port in use: provisional until decided alone.</summary>
    public readonly ConcurrentBag<CollisionKill> CollisionKills = new();
    public void CountStalled() => Interlocked.Increment(ref stalled);
    public void CountDeadline() => Interlocked.Increment(ref deadline);
    public void CountBailRecheck(string why)
    {
        Interlocked.Increment(ref bailRechecks);
        BailRecheckReasons.AddOrUpdate(why, 1, (_, n) => n + 1);
    }
    public void CountCountConfirmed() => Interlocked.Increment(ref countConfirmed);
    /// <summary>Every mutant this phase ran, by id: a cold run decides its verdict.</summary>
    public readonly ConcurrentDictionary<int, bool> Ran = new();

    /// <summary>Several suites' cold phases as the run's (ADR 0002); one is itself.</summary>
    public static ColdPhaseOutcome Combine(IReadOnlyList<ColdPhaseOutcome> phases)
    {
        if (phases.Count == 1)
        {
            return phases[0];
        }

        var all = new ColdPhaseOutcome();
        foreach (var p in phases)
        {
            all.stalled += p.stalled;
            all.deadline += p.deadline;
            all.bailRechecks += p.bailRechecks;
            all.countConfirmed += p.countConfirmed;
            foreach (var (why, n) in p.BailRecheckReasons)
            {
                all.BailRecheckReasons.AddOrUpdate(why, n, (_, had) => had + n);
            }
            foreach (var kill in p.CollisionKills)
            {
                all.CollisionKills.Add(kill);
            }
            foreach (var (id, ran) in p.Ran)
            {
                all.Ran[id] = ran;
            }
        }
        return all;
    }
}
