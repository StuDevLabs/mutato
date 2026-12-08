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
/// It doesn't get it wrong evenly at the light end (#610). A cheap mutant still pays for what no prediction
/// counts: a clean replay of the failing test, a fresh worker when that replay fails too (7 s on NodaTime), a hard
/// kill waiting out its budget. On a scoped NodaTime run the mutants predicted at 0.6-1.7 s cost 6-10 s of lane time
/// each, and the ones predicted at 10 ms cost 0.3-3 s; with 95% of the predicted work done and 80% of the mutants
/// still queued, the projection read "&lt;1m left" with 12 minutes to go. So two things guard it:
/// <list type="bullet">
/// <item><b>A per-mutant floor.</b> What the latest finishes cost beyond their prediction (at the sweep's own cost per
/// predicted ms) is a cost each mutant left will pay too: its low decile, times the queue, over the lanes still finishing. It is zero
/// while costs track the prediction, as they do through a run's heavy head.</item>
/// <item><b>The recent pace.</b> Nothing in a run's heavy head says what its light tail will cost: a Markdig and a
/// NodaTime look alike there, and one tail runs as predicted while the other runs ten times over. So the estimate is
/// <see cref="Reading.Firm"/> only while the pace of the latest finishes (the queue at the time per mutant they took)
/// is within <see cref="FirmFactor"/>× of it, either way. Otherwise the line says how many mutants are queued, and gives the
/// estimate only as what the prediction says: it is no bound either way (early on it can still run high). Under a longest-first queue the pace overstates (the rest are cheaper), so a
/// firm reading means the two bracket the truth closely.</item>
/// </list>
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
/// A <b>pass</b> after the sweep counts from when it starts (<see cref="PassStarted(string, int, double, int)"/>) to
/// when it ends: its runs left at its own rate once a round of its slots has finished, and at its estimate before.
/// NodaTime's snapshot pass reran 283 survivors in fresh workers for 16 minutes after the last cold run, under
/// "&lt;1m left" (#772).
/// </para>
/// <para>
/// Not counted: what runs after the sweep without a pass (isolation audit, other rechecks, the report), passes that
/// have yet to start, and warm-first survivors that have yet to join the cold queue. So the estimate can grow.
/// </para>
/// Thread-safe: the plain UI reports from the lane threads.
/// </summary>
internal sealed class SweepEta
{
    /// <summary>The least sweep time before warm progress reads as a rate: lanes are still spawning and
    /// JIT-ing before it.</summary>
    internal const double MinWarmMs = 15_000;
    /// <summary>The least share of the predicted warm work done before it reads as a rate.</summary>
    internal const double MinWarmShare = 0.02;
    /// <summary>The recent window, for the pace and the floor: this share of the sweep so far, and at least
    /// <see cref="MinRecentMs"/>. Long enough that lanes finishing in step don't read as a burst.</summary>
    internal const double RecentShare = 0.25;
    internal const double MinRecentMs = 30_000;
    /// <summary>How far the recent pace may sit above the estimate with the estimate still firm.</summary>
    internal const double FirmFactor = 3;
    /// <summary>The share of the latest finishes allowed to cost less than the floor.</summary>
    internal const double FloorQuantile = 0.1;
    /// <summary>The fewest finishes in the recent window that make a floor.</summary>
    internal const int MinFloorSamples = 8;

    /// <summary>One reading of the time left. <paramref name="Firm"/>: the recent pace agrees with it; otherwise
    /// <paramref name="Left"/> is only what the prediction says and <paramref name="Queued"/> (warm and cold mutants not yet decided)
    /// is the honest measure.</summary>
    public readonly record struct Reading(TimeSpan Left, bool Firm, int Queued);

    /// <summary>How far the pass after the sweep has got, for the progress line.</summary>
    public readonly record struct PassProgress(string What, int Done, int Count);

    private readonly object gate = new();
    private readonly IReadOnlyDictionary<int, double> weights;
    private readonly double totalWeight;
    private readonly double coldRunMs;
    private readonly int coldSlots;
    private readonly HashSet<int> warmFinished = new();
    private double doneWeight;
    private bool warmPhaseDone;
    private int coldTotal, coldDone, coldDoneAfterWarm;
    // Each lane's last finish, so a finish is timed from its lane's previous one: that interval is everything the
    // lane spent on the mutant, the respawn after a kill included. A lane's first finish has no interval (it carries
    // the worker's start).
    private readonly Dictionary<int, double> laneLastMs = new();
    // Every warm finish in order: when, on which lane, the lane time it took (NaN for a lane's first), and its
    // predicted cost.
    private readonly List<(double AtMs, int Lane, double LaneMs, double Weight)> finishes = new();
    private double timedLaneMs, timedWeight;
    // The live UI reads every frame; the floor only moves when a finish lands or the window slides past one.
    private (int Count, int From, double Ms) floorCache = (-1, -1, 0);
    // Cold runs in flight, by mutant id, and when each started.
    private readonly Dictionary<int, double> coldInFlight = new();
    // The runs in flight when the lanes drained: they started under contention, so they say nothing of the
    // uncontended pace, whatever order they finish in. The post-drain interval opens when the last of them finishes,
    // and only a run that started inside it counts toward the rate.
    private HashSet<int>? drainBatch;
    private double postDrainFromMs;
    private double? firstColdStartMs;
    // The pass after the sweep, while it runs: its runs, the estimate of one and how many go at once, when it started
    // and when its latest run finished. Timed on this object's own clock unless a caller gives the time.
    private (string What, int Count, int Done, double RunMs, int Slots, double StartMs, double LastMs)? pass;
    private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();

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

    /// <param name="lane">The lane that ran it.</param>
    /// <param name="nowMs">Time since the sweep started.</param>
    public void WarmFinished(int id, int lane, double nowMs)
    {
        lock (gate)
        {
            var weight = weights.GetValueOrDefault(id);
            if (warmFinished.Add(id))
            {
                doneWeight += weight;
            }

            // Reports arrive from several lanes; keep the record in time order for the window's binary search.
            var at = finishes.Count > 0 ? Math.Max(nowMs, finishes[^1].AtMs) : nowMs;
            var laneMs = double.NaN;
            if (laneLastMs.TryGetValue(lane, out var last))
            {
                laneMs = Math.Max(0, at - last);
                timedLaneMs += laneMs;
                timedWeight += weight;
            }

            laneLastMs[lane] = at;
            finishes.Add((at, lane, laneMs, weight));
        }
    }

    /// <summary>A withdrawn verdict: the mutant goes back in the queue, and its share with it. The lane time it took
    /// stays spent.</summary>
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

    /// <summary>A pass after the sweep starts: <paramref name="count"/> runs of about <paramref name="runMs"/> each,
    /// <paramref name="slots"/> at a time. What the time left counts until <see cref="PassEnded"/>.</summary>
    public void PassStarted(string what, int count, double runMs, int slots) =>
        PassStarted(what, count, runMs, slots, clock.Elapsed.TotalMilliseconds);

    internal void PassStarted(string what, int count, double runMs, int slots, double nowMs)
    {
        lock (gate)
        {
            pass = (what, count, 0, runMs, Math.Max(1, slots), nowMs, nowMs);
        }
    }

    /// <summary>One of the pass's runs is done, whatever it decided.</summary>
    public void PassFinishedOne() => PassFinishedOne(clock.Elapsed.TotalMilliseconds);

    internal void PassFinishedOne(double nowMs)
    {
        lock (gate)
        {
            if (pass is { } p)
            {
                pass = p with { Done = p.Done + 1, LastMs = Math.Max(p.LastMs, nowMs) };
            }
        }
    }

    public void PassEnded()
    {
        lock (gate)
        {
            pass = null;
        }
    }

    /// <summary>The pass after the sweep, while one runs.</summary>
    public PassProgress? Pass
    {
        get
        {
            lock (gate)
            {
                return pass is { } p ? new PassProgress(p.What, p.Done, p.Count) : null;
            }
        }
    }

    /// <summary>The sweep's time left at <paramref name="nowMs"/> (time since the sweep started), or null while
    /// there's no rate to read yet. Only what the prediction says unless <see cref="Read"/> says it is firm.</summary>
    public TimeSpan? Remaining(double nowMs) => Read(nowMs)?.Left;

    /// <summary>The sweep's time left at <paramref name="nowMs"/>, whether the recent pace bears it out, and how
    /// many mutants are queued; null while there's no rate to read yet.</summary>
    public Reading? Read(double nowMs)
    {
        lock (gate)
        {
            var warm = WarmLeftMs(nowMs);
            if (warm is null)
            {
                return null;
            }

            var (warmMs, firm) = warm.Value;
            var left = Math.Max(warmMs, ColdLeftMs(nowMs, warmMs)) + PassLeftMs();
            var queued = weights.Count - warmFinished.Count + Math.Max(0, coldTotal - coldDone)
                + (pass is { } p ? Math.Max(0, p.Count - p.Done) : 0);
            return new Reading(TimeSpan.FromMilliseconds(left), firm, queued);
        }
    }

    private (double Ms, bool Firm)? WarmLeftMs(double nowMs)
    {
        // Mutants queued with nothing predicted (no measured covering test) still cost a run each, so only an empty
        // queue is done: the floor and the pace still read the rest.
        var left = Math.Max(0, totalWeight - doneWeight);
        var queued = weights.Count - warmFinished.Count;
        if (warmPhaseDone || queued <= 0)
        {
            return (0, true);
        }

        if (nowMs < MinWarmMs || doneWeight < MinWarmShare * totalWeight)
        {
            return null;
        }

        var windowMs = Math.Max(MinRecentMs, RecentShare * nowMs);
        var from = FirstAtOrAfter(nowMs - windowMs);
        var estimate = Math.Max(nowMs * left / doneWeight, queued * FloorMs(from));
        var recent = finishes.Count - from;
        var pace = recent > 0 ? queued * windowMs / recent : double.PositiveInfinity;
        // Agreement both ways: an estimate far under the pace is the light-tail collapse, and one far over it reads
        // the start-up or a costly head as the rest of the run (the pace already overstates a longest-first queue).
        var floored = Math.Max(estimate, 1);
        return (estimate, pace <= FirmFactor * floored && floored <= FirmFactor * pace);
    }

    /// <summary>The wall time a queued mutant costs at least: the lane time beyond its prediction (at the sweep's own
    /// lane time per predicted ms), its <see cref="FloorQuantile"/> over the finishes from <paramref name="from"/> on,
    /// shared across the lanes that finished one of them. Lanes the sweep has stopped (LaneSizing, memory) finish
    /// nothing in the window, so they don't count; a lane still busy on one long mutant doesn't either, which only
    /// raises the floor.</summary>
    private double FloorMs(int from)
    {
        if (floorCache.Count == finishes.Count && floorCache.From == from)
        {
            return floorCache.Ms;
        }

        var ms = ComputeFloorMs(from);
        floorCache = (finishes.Count, from, ms);
        return ms;
    }

    private double ComputeFloorMs(int from)
    {
        if (timedWeight <= 0)
        {
            return 0;
        }

        var perWeight = timedLaneMs / timedWeight;
        var excess = new List<double>(finishes.Count - from);
        var lanes = new HashSet<int>();
        for (var i = from; i < finishes.Count; i++)
        {
            var (_, lane, laneMs, weight) = finishes[i];
            lanes.Add(lane);
            if (!double.IsNaN(laneMs))
            {
                excess.Add(Math.Max(0, laneMs - perWeight * weight));
            }
        }

        if (excess.Count < MinFloorSamples)
        {
            return 0;
        }

        excess.Sort();
        return excess[(int)(FloorQuantile * (excess.Count - 1))] / lanes.Count;
    }

    private int FirstAtOrAfter(double ms)
    {
        int lo = 0, hi = finishes.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (finishes[mid].AtMs < ms)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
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

    /// <summary>The pass's runs left: at its own rate once a round of its slots has finished (read from its finishes,
    /// so the clock that times them needn't be the reader's), at its estimate before.</summary>
    private double PassLeftMs()
    {
        if (pass is not { } p || p.Count <= p.Done)
        {
            return 0;
        }

        var left = p.Count - p.Done;

        return p.Done >= p.Slots && p.LastMs > p.StartMs
            ? left * (p.LastMs - p.StartMs) / p.Done
            : Math.Ceiling((double)left / p.Slots) * p.RunMs;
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

    /// <summary>A reading for the progress line: "~12m left" when firm; otherwise the queue first, and the estimate
    /// marked as the prediction's ("4786 queued, ~7m by prediction"), since the recent pace doesn't bear it out and it
    /// bounds nothing either way.</summary>
    public static string Describe(Reading reading)
    {
        if (reading.Firm)
        {
            return $"{Format(reading.Left)} left";
        }

        var queued = $"{reading.Queued} queued";
        return reading.Left.TotalSeconds < 60 ? queued : $"{queued}, {Format(reading.Left)} by prediction";
    }
}
