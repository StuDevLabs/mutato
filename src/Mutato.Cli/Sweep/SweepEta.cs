namespace Mutato.Cli.Sweep;

/// <summary>
/// How long the sweep has left, for the progress line. Without it a big run reads
/// <c>186/5736 mutants (1150s …)</c>, and a 20-minute run looks like a 4-hour one.
/// <para>
/// <b>Warm</b> work left is the sum of what each queued mutant should cost a lane, over the lanes at work. The
/// prediction (<see cref="SweepBudget.PredictedMs"/>) is the whole covering set's time, and only a survivor pays it:
/// a kill stops at its first failing test, and covering tests run fastest-first. So one ratio of time to predicted work
/// can't price both. The warm queue is longest-first, its head is nearly all kills, and a ratio read there prices the
/// survivors behind it at a small fraction of what they take. Each queued mutant is priced as both instead:
/// <list type="bullet">
/// <item><b>A survivor</b> costs its prediction times what the survivors so far took over theirs.</item>
/// <item><b>A kill</b> costs in proportion to the cube root of its prediction, at the rate of the latest kills. A kill
/// carries costs no prediction counts (a clean replay of the failing test, a fresh worker), so a light one costs far
/// more than its share of a wide one, and a wide one far less than its prediction.</item>
/// <item><b>The chance it survives</b> is the share of the latest finishes that did, held toward
/// <see cref="PriorSurvival"/> while there are few.</item>
/// </list>
/// A mutant in flight for much longer than a kill takes is priced as a survivor, less the time it has had: the
/// survivors of a wide head finish last, so the finishes alone show none until late.
/// </para>
/// <para>
/// Nothing in a run's heavy head says for sure what its light tail will cost. So the estimate is
/// <see cref="Reading.Firm"/> only while the pace of the latest finishes (the queue at the time per mutant they took)
/// is within <see cref="FirmFactor"/>× of it, either way, and never while what a survivor costs is still a guess. Otherwise the line says how many mutants are queued, and
/// gives the estimate only as what the prediction says: it is no bound either way.
/// </para>
/// <para>
/// <b>Cold</b> runs overlap the warm lanes, so the time left is whichever half finishes last. While the lanes run, the
/// cold runs share the CPU with them and crawl; once the lanes drain they speed up to about their up-front estimate
/// (<see cref="ColdBudget.EstimatedRunMs"/>, spread over the cold slots). So the cold half is the observed cold rate
/// until the warm half is due to end, and the estimate for what is left after it, rather than carrying the crawl on.
/// After the lanes drain, the rate is read again once a round of slots has finished, counted from when
/// the runs in flight at the drain have finished: they started under contention.
/// </para>
/// <para>
/// A <b>pass</b> after the sweep counts from when it starts (<see cref="PassStarted(string, int, double, int)"/>) to
/// when it ends: its runs left at its own rate once a round of its slots has finished, and at its estimate before.
/// A snapshot pass can rerun hundreds of survivors in fresh workers long after the last cold run.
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
    /// <summary>The least share of the predicted warm work done before it reads as a rate, while too few finishes are
    /// timed to price a kill and a survivor apart.</summary>
    internal const double MinWarmShare = 0.02;
    /// <summary>The recent window, for the pace, the price of a kill and the share that survive: this share of the
    /// sweep so far, and at least <see cref="MinRecentMs"/>. Long enough that lanes finishing in step don't read as a burst.</summary>
    internal const double RecentShare = 0.25;
    internal const double MinRecentMs = 30_000;
    /// <summary>How far apart the recent pace and the estimate may sit, either way, with the estimate still firm.</summary>
    internal const double FirmFactor = 2.5;
    /// <summary>The fewest timed finishes that price a mutant, and the fewest kills in the recent window that price a
    /// kill (with fewer, every kill so far does).</summary>
    internal const int MinTimed = 8;
    /// <summary>The most kills that price a kill, the latest first: enough to even out, few enough that a queue turning
    /// from wide mutants to light ones shows soon.</summary>
    internal const int MaxKills = 100;
    /// <summary>The share of mutants taken to survive before any finish, and how many finishes that counts as.</summary>
    internal const double PriorSurvival = 0.25;
    internal const double PriorFinishes = 10;
    /// <summary>The predicted time a survivor is taken to have cost exactly, before any has finished.</summary>
    internal const double PriorSurvivorMs = 2_000;
    /// <summary>The prediction at or under which a mutant costs a run, whatever was predicted.</summary>
    internal const double LightMs = 1;
    /// <summary>How many times a kill's cost a mutant in flight has taken once it is priced as a survivor.</summary>
    internal const double OutlastsKill = 2;

    /// <summary>One reading of the time left. <paramref name="Firm"/>: the recent pace agrees with it; otherwise
    /// <paramref name="Left"/> is only what the prediction says and <paramref name="Queued"/> (warm and cold mutants not yet decided)
    /// is the honest measure.</summary>
    public readonly record struct Reading(TimeSpan Left, bool Firm, int Queued);

    /// <summary>How far the pass after the sweep has got, for the progress line.</summary>
    public readonly record struct PassProgress(string What, int Done, int Count);

    private readonly object gate = new();
    private readonly IReadOnlyDictionary<int, double> weights;
    private readonly bool measured;
    private readonly double totalWeight;
    // What the warm mutants yet to finish were predicted to cost.
    private readonly Dictionary<int, double> queue;
    private readonly double coldRunMs;
    private readonly int coldSlots;
    private double doneWeight;
    private bool warmPhaseDone;
    private int coldTotal, coldDone, coldDoneAfterWarm;
    // Each lane's last finish, so a finish is timed from its lane's previous one: that interval is everything the
    // lane spent on the mutant, the respawn after a kill included. A lane's first finish has no interval (it carries
    // the worker's start).
    private readonly Dictionary<int, double> laneLastMs = new();
    // The mutant each lane is on, and when it started.
    private readonly Dictionary<int, (int Id, double StartMs)> laneMutant = new();
    // Every warm finish in order: when, on which lane, the lane time it took (NaN for a lane's first), its predicted
    // cost, and whether it survived.
    private readonly List<(double AtMs, int Lane, double LaneMs, double Weight, bool Survived)> finishes = new();
    private int timed, timedKills;
    private double survivorLaneMs, survivorWeight, killRates;
    // Survivors predicted at next to nothing, and their lane time: no multiple of their prediction prices them.
    private int lightSurvivors;
    private double lightSurvivorMs;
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
    private readonly TimeProvider time;
    private readonly long began;

    /// <param name="warmPredictedMs">Each warm mutant this sweep runs, by id, and its predicted cost. When nothing
    /// was measured (every prediction zero), mutants are counted instead.</param>
    /// <param name="coldCount">Cold runs queued at the start.</param>
    /// <param name="coldRunMs">The up-front estimate of one cold run.</param>
    /// <param name="coldSlots">How many cold runs may go at once.</param>
    /// <param name="time">The clock a pass is timed on when the caller gives no time.</param>
    public SweepEta(IReadOnlyDictionary<int, double> warmPredictedMs, int coldCount, double coldRunMs, int coldSlots,
        TimeProvider time)
    {
        this.time = time;
        began = time.GetTimestamp();
        measured = warmPredictedMs.Values.Sum() > 0;
        weights = measured ? warmPredictedMs : warmPredictedMs.ToDictionary(kv => kv.Key, _ => 1.0);
        totalWeight = weights.Values.Sum();
        queue = new Dictionary<int, double>(weights);
        coldTotal = coldCount;
        this.coldRunMs = coldRunMs;
        this.coldSlots = Math.Max(1, coldSlots);
    }

    /// <param name="lane">The lane that runs it.</param>
    /// <param name="nowMs">Time since the sweep started.</param>
    public void WarmStarted(int id, int lane, double nowMs)
    {
        lock (gate)
        {
            laneMutant[lane] = (id, nowMs);
        }
    }

    /// <summary>The lane is done with a mutant. One it never started (<see cref="WarmStarted"/>) it skipped, since a cold
    /// run had claimed it: that leaves the queue but says nothing of what a mutant costs.</summary>
    /// <param name="lane">The lane that ran it.</param>
    /// <param name="survived">Whether its covering tests all passed, so it paid for every one of them.</param>
    /// <param name="nowMs">Time since the sweep started.</param>
    public void WarmFinished(int id, int lane, bool survived, double nowMs)
    {
        lock (gate)
        {
            var weight = weights.GetValueOrDefault(id);
            if (queue.Remove(id))
            {
                doneWeight += weight;
            }

            // Reports arrive from several lanes; keep the record in time order for the window's binary search.
            var at = finishes.Count > 0 ? Math.Max(nowMs, finishes[^1].AtMs) : nowMs;
            var ran = laneMutant.Remove(lane, out var on) && on.Id == id;
            if (!ran)
            {
                if (laneLastMs.ContainsKey(lane))
                {
                    laneLastMs[lane] = at;
                }

                return;
            }

            var laneMs = double.NaN;
            if (laneLastMs.TryGetValue(lane, out var last))
            {
                laneMs = Math.Max(0, at - last);
                timed++;
                if (survived)
                {
                    survivorLaneMs += laneMs;
                    survivorWeight += weight;
                    if (weight <= LightMs)
                    {
                        lightSurvivors++;
                        lightSurvivorMs += laneMs;
                    }
                }
                else
                {
                    timedKills++;
                    killRates += laneMs / KillWidth(weight);
                }
            }

            laneLastMs[lane] = at;
            finishes.Add((at, lane, laneMs, weight, survived));
        }
    }

    /// <summary>A withdrawn verdict: the mutant goes back in the queue, and its share with it. The lane time it took
    /// stays spent.</summary>
    public void WarmRequeued(int id)
    {
        lock (gate)
        {
            if (weights.TryGetValue(id, out var weight) && queue.TryAdd(id, weight))
            {
                doneWeight -= weight;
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
        PassStarted(what, count, runMs, slots, time.GetElapsedTime(began).TotalMilliseconds);

    internal void PassStarted(string what, int count, double runMs, int slots, double nowMs)
    {
        lock (gate)
        {
            pass = (what, count, 0, runMs, Math.Max(1, slots), nowMs, nowMs);
        }
    }

    /// <summary>One of the pass's runs is done, whatever it decided.</summary>
    public void PassFinishedOne() => PassFinishedOne(time.GetElapsedTime(began).TotalMilliseconds);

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
            var queued = queue.Count + Math.Max(0, coldTotal - coldDone)
                + (pass is { } p ? Math.Max(0, p.Count - p.Done) : 0);
            return new Reading(TimeSpan.FromMilliseconds(left), firm, queued);
        }
    }

    private (double Ms, bool Firm)? WarmLeftMs(double nowMs)
    {
        // Mutants queued with nothing predicted (no measured covering test) still cost a run each, so only an empty
        // queue is done.
        var queued = queue.Count;
        if (warmPhaseDone || queued == 0)
        {
            return (0, true);
        }

        if (nowMs < MinWarmMs || (timed < MinTimed && doneWeight < MinWarmShare * totalWeight))
        {
            return null;
        }

        var windowMs = Math.Max(MinRecentMs, RecentShare * nowMs);
        var from = FirstAtOrAfter(nowMs - windowMs);
        var (estimate, guessed) = timed < MinTimed
            ? (nowMs * Math.Max(0, totalWeight - doneWeight) / doneWeight, false)
            : PricedMs(nowMs, from);
        var recent = finishes.Count - from;
        var pace = recent > 0 ? queued * windowMs / recent : double.PositiveInfinity;
        // Agreement both ways: an estimate far under the pace has yet to see what the tail costs, and one far over it
        // reads a costly head as the rest of the run.
        var floored = Math.Max(estimate, 1);
        return (estimate, !guessed && pace <= FirmFactor * floored && floored <= FirmFactor * pace);
    }

    /// <summary>The lane time the queue should cost, over the lanes at work: those on a mutant or that finished one
    /// from <paramref name="from"/> on. A lane the sweep has stopped (LaneSizing, memory) does neither. Guessed while
    /// mutants in flight look like survivors and too few have finished to say what one costs.</summary>
    private (double Ms, bool Guessed) PricedMs(double nowMs, int from)
    {
        var lanes = laneMutant.Keys.ToHashSet();
        double recentKillRates = 0;
        int recentKills = 0, recentSurvivors = 0;
        for (var i = finishes.Count - 1; i >= from; i--)
        {
            var (_, lane, laneMs, weight, survived) = finishes[i];
            lanes.Add(lane);
            if (survived)
            {
                recentSurvivors++;
            }
            else if (!double.IsNaN(laneMs) && recentKills < MaxKills)
            {
                recentKills++;
                recentKillRates += laneMs / KillWidth(weight);
            }
        }

        // The mean of each kill's own rate, not their total time over their total width: a few wide kills would outvote
        // the light ones, which most of the queue is like.
        var killRate = recentKills >= MinTimed ? recentKillRates / recentKills
            : timedKills > 0 ? killRates / timedKills
                : 0;
        // Counted mutants have no predicted time for a survivor to match.
        var prior = measured ? PriorSurvivorMs : 0;
        var survivorRate = survivorWeight + prior > 0 ? (survivorLaneMs + prior) / (survivorWeight + prior) : 0;
        var survival = (recentSurvivors + PriorSurvival * PriorFinishes) / (finishes.Count - from + PriorFinishes);

        var lightRunMs = lightSurvivors > 0 ? lightSurvivorMs / lightSurvivors : 0;

        double Priced(double weight)
        {
            var kill = killRate * KillWidth(weight);
            var survivor = Math.Max(survivorRate * weight, kill);
            if (weight <= LightMs)
            {
                survivor = Math.Max(survivor, lightRunMs);
                // It costs about a run either way, so with no kill timed yet the survivors price both.
                kill = timedKills > 0 ? kill : lightRunMs;
            }

            return survival * survivor + (1 - survival) * kill;
        }

        var left = queue.Values.Sum(Priced);
        var outlasting = false;
        foreach (var (id, startMs) in laneMutant.Values)
        {
            if (queue.TryGetValue(id, out var weight)
                && nowMs - startMs > OutlastsKill * killRate * KillWidth(weight))
            {
                outlasting = true;
                left += Math.Max(0, survivorRate * weight - (nowMs - startMs)) - Priced(weight);
            }
        }

        // No lane at work: every one is between mutants or starting, so the lanes seen so far are the best count.
        return (left / Math.Max(1, lanes.Count > 0 ? lanes.Count : laneLastMs.Count),
            outlasting && survivorWeight < prior);
    }

    /// <summary>What a kill's cost goes by. A mutant predicted at next to nothing still costs a run.</summary>
    private static double KillWidth(double weight) => Math.Cbrt(Math.Max(LightMs, weight));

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
