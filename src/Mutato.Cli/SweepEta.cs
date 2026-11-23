namespace Mutato.Cli;

/// <summary>
/// How long the sweep has left (#573), for the progress line. Without it a NodaTime or CsvHelper run reads
/// <c>186/5736 mutants (1150s …)</c>, and a 20-minute run looks like a 4-hour one.
/// <para>
/// <b>Warm</b> progress is weighed by each mutant's predicted cost (<see cref="SweepBudget.PredictedMs"/>), not
/// counted. The warm queue is longest-first, so the first mutants to finish are the dearest; a count-based rate read
/// then takes them as typical and overstates the rest many times over. The ratio of elapsed time to predicted work
/// done absorbs whatever the prediction gets wrong on this machine (contention, kills that stop at their first
/// failing test), as long as it gets it wrong evenly.
/// </para>
/// <para>
/// <b>Cold</b> runs overlap the warm lanes, so the time left is whichever half finishes last. While the lanes run, the
/// cold runs share the CPU with them and crawl; once the lanes drain they speed up to about their up-front estimate
/// (<see cref="ColdBudget.EstimatedRunMs"/>, spread over the cold slots). So the cold half is the observed cold rate
/// until the warm half is due to end, and the estimate for what is left after it. On a scoped Scriban run the
/// estimate put the post-warm cold tail at 167 s against 173 s measured, where carrying the crawl on said nearly
/// twice that. After the lanes drain, the rate is read again once a round of slots has finished, counted from when
/// the runs in flight at the drain have finished: they started under contention.
/// </para>
/// <para>
/// Not counted: what runs after the sweep (isolation audit, snapshot and survivor rechecks, the report), and
/// warm-first survivors that have yet to join the cold queue. So the estimate is of the sweep, and can grow.
/// </para>
/// Thread-safe: the plain UI reports from the lane threads.
/// </summary>
public sealed class SweepEta
{
    /// <summary>The least sweep time before warm progress reads as a rate: lanes are still spawning and
    /// JIT-ing before it.</summary>
    internal const double MinWarmMs = 15_000;
    /// <summary>The least share of the predicted warm work done before it reads as a rate.</summary>
    internal const double MinWarmShare = 0.02;

    private readonly object gate = new();
    private readonly IReadOnlyDictionary<int, double> weights;
    private readonly double totalWeight;
    private readonly double coldRunMs;
    private readonly int coldSlots;
    private readonly HashSet<int> warmFinished = new();
    private double doneWeight;
    private bool warmPhaseDone;
    private int coldTotal, coldDone, coldDoneAfterWarm;
    // Cold runs in flight, by mutant id, and when each started.
    private readonly Dictionary<int, double> coldInFlight = new();
    // The runs in flight when the lanes drained: they started under contention, so they say nothing of the
    // uncontended pace, whatever order they finish in. The post-drain interval opens when the last of them finishes,
    // and only a run that started inside it counts toward the rate.
    private HashSet<int>? drainBatch;
    private double postDrainFromMs;
    private double? firstColdStartMs;

    /// <param name="warmPredictedMs">Each warm mutant this sweep runs, by id, and its predicted cost. When nothing
    /// was measured (every prediction zero), mutants are counted instead.</param>
    /// <param name="coldCount">Cold runs queued at the start.</param>
    /// <param name="coldRunMs">The up-front estimate of one cold run.</param>
    /// <param name="coldSlots">How many cold runs may go at once.</param>
    public SweepEta(IReadOnlyDictionary<int, double> warmPredictedMs, int coldCount, double coldRunMs, int coldSlots)
    {
        var measured = warmPredictedMs.Values.Sum() > 0;
        weights = measured ? warmPredictedMs : warmPredictedMs.ToDictionary(kv => kv.Key, _ => 1.0);
        totalWeight = weights.Values.Sum();
        coldTotal = coldCount;
        this.coldRunMs = coldRunMs;
        this.coldSlots = Math.Max(1, coldSlots);
    }

    public void WarmFinished(int id)
    {
        lock (gate)
        {
            if (warmFinished.Add(id))
            {
                doneWeight += weights.GetValueOrDefault(id);
            }
        }
    }

    /// <summary>A withdrawn verdict: the mutant goes back in the queue, and its share with it.</summary>
    public void WarmRequeued(int id)
    {
        lock (gate)
        {
            if (warmFinished.Remove(id))
            {
                doneWeight -= weights.GetValueOrDefault(id);
            }
        }
    }

    public void WarmPhaseDone(double nowMs)
    {
        lock (gate)
        {
            warmPhaseDone = true;
            postDrainFromMs = nowMs;
            drainBatch = [.. coldInFlight.Keys];
        }
    }

    public void ColdQueued()
    {
        lock (gate)
        {
            coldTotal++;
        }
    }

    public void ColdStarted(int id, double nowMs)
    {
        lock (gate)
        {
            firstColdStartMs ??= nowMs;
            coldInFlight[id] = nowMs;
        }
    }

    public void ColdFinished(int id, double nowMs)
    {
        lock (gate)
        {
            firstColdStartMs ??= nowMs;
            coldDone++;
            double? startedMs = coldInFlight.Remove(id, out var s) ? s : null;
            if (drainBatch is null)
            {
                return;
            }

            if (drainBatch.Remove(id))
            {
                if (drainBatch.Count == 0)
                {
                    postDrainFromMs = nowMs;
                }
            }
            else if (drainBatch.Count == 0 && startedMs >= postDrainFromMs)
            {
                coldDoneAfterWarm++;
            }
        }
    }

    /// <summary>The sweep's time left at <paramref name="nowMs"/> (time since the sweep started), or null while
    /// there's no rate to read yet.</summary>
    public TimeSpan? Remaining(double nowMs)
    {
        lock (gate)
        {
            var warm = WarmLeftMs(nowMs);
            if (warm is null)
            {
                return null;
            }

            return TimeSpan.FromMilliseconds(Math.Max(warm.Value, ColdLeftMs(nowMs, warm.Value)));
        }
    }

    private double? WarmLeftMs(double nowMs)
    {
        var left = totalWeight - doneWeight;
        if (warmPhaseDone || left <= 0)
        {
            return 0;
        }

        if (nowMs < MinWarmMs || doneWeight < MinWarmShare * totalWeight)
        {
            return null;
        }

        return nowMs * left / doneWeight;
    }

    private double ColdLeftMs(double nowMs, double warmLeftMs)
    {
        double left = coldTotal - coldDone;
        if (left <= 0)
        {
            return 0;
        }

        if (warmPhaseDone)
        {
            return coldDoneAfterWarm >= coldSlots && nowMs > postDrainFromMs
                ? left * (nowMs - postDrainFromMs) / coldDoneAfterWarm
                : Uncontended(left);
        }

        if (coldDone == 0 || firstColdStartMs is not { } start || nowMs <= start)
        {
            return Uncontended(left);
        }

        // The crawl until the lanes drain, then the estimate for the rest.
        var msPerRun = (nowMs - start) / coldDone;
        var duringWarm = warmLeftMs / msPerRun;
        return duringWarm >= left ? left * msPerRun : warmLeftMs + Uncontended(left - duringWarm);
    }

    /// <summary>Cold runs with the CPU to themselves: the estimate, a round of slots at a time.</summary>
    private double Uncontended(double runs) => Math.Ceiling(runs / coldSlots) * coldRunMs;

    /// <summary>Time left as a reader plans around it: minutes, rounded up, and hours past the hour.</summary>
    public static string Format(TimeSpan left)
    {
        if (left.TotalSeconds < 60)
        {
            return "<1m";
        }

        var minutes = (int)Math.Ceiling(left.TotalMinutes);
        return minutes < 60 ? $"~{minutes}m" : $"~{minutes / 60}h{minutes % 60:D2}m";
    }
}
