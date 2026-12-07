namespace Mutato.Cli;

/// <summary>
/// The warm lanes whose worker spun the CPU far above the suite's own share, and when (#854). DedicatedThreadPool's
/// mutants that stop its idle workers parking keep about four cores busy with the suite at rest (its coverage pass kept
/// 0.16 busy). Alone, each passes in its usual 3 s; two of them beside each other and fourteen other lanes starved the
/// box, and both were hard-killed, one by an assertion in the pool that only fires when its threads are starved. A
/// timeout or a hard kill in such a window is a neighbour's doing as likely as the mutant's, whatever the worker's exit
/// code, so the scoring sweep holds it for a reading alone, reads it first, and reads it even once the re-score has
/// stopped on a run of real hangs (<see cref="AloneRescore"/>).
/// <para>
/// The scoring sweep samples each lane's worker every <see cref="SampleMs"/>. A sample spins when the worker used at
/// least <see cref="ThresholdCores"/> over it: <see cref="ShareMultiple"/> times the cores the coverage pass kept busy,
/// and never under <see cref="MinCores"/>. A mutant that loops on one thread (a plain hang) uses one core, which
/// starves nothing on a box with a core per lane, so it never counts.
/// </para>
/// <para>
/// Cores alone also catch a lane busy with the suite's own threads: Polly's ordinary tests kept 2.0-2.3 cores busy,
/// and Kevlar's 2.0-4.8. So a sample spins only while the active mutant's own code is running fast too: the runtime
/// counts each run of the active mutant's point and every 64th pass of a woven loop under it
/// (<c>MutantContext.MutantTicks</c>), and the worker reports the rate. DedicatedThreadPool's spinners ran theirs 0.4-20
/// million times a second in every sample; the busy lanes that weren't spinning ran theirs at most 205 thousand times
/// a second, and Polly's lane did so for one half-second only, as its mutant started (the stack-signals spike). A sample
/// spins when its mutant ran at least <see cref="MinTicksPerSecond"/> in it and in the lane's sample before.
/// </para>
/// </summary>
internal sealed class SpinWatch(double suiteCores)
{
    /// <summary>How often the scoring sweep samples each lane's worker.</summary>
    public const int SampleMs = 500;

    /// <summary>The fewest cores a worker spins at: more than one thread's worth, so a single-threaded loop never
    /// counts.</summary>
    public const double MinCores = 2.0;

    /// <summary>How many times the suite's own share a worker spins at.</summary>
    public const double ShareMultiple = 4.0;

    /// <summary>How fast the active mutant's own code runs, in ticks a second, in a sample that can spin.</summary>
    public const double MinTicksPerSecond = 100_000;

    private readonly Lock gate = new();
    private readonly Dictionary<int, (object Worker, TimeSpan Cpu, TimeSpan At, int? Hot)> last = new();
    private readonly List<(int Lane, TimeSpan From, TimeSpan To)> spins = new();

    /// <summary>The cores a worker spins at: <see cref="ShareMultiple"/> times what the coverage pass kept busy, at
    /// least <see cref="MinCores"/>.</summary>
    public double ThresholdCores
    {
        get;
    } = Math.Max(MinCores, ShareMultiple * Math.Max(0, suiteCores));

    /// <summary>Takes a sample of <paramref name="lane"/>'s <paramref name="worker"/>: the CPU it has used in all
    /// (<paramref name="cpu"/>) at <paramref name="at"/>, on the sweep's clock, and how fast its active mutant's code ran
    /// lately (<paramref name="ticks"/>, null when the worker hasn't said). Returns the cores it used since the lane's
    /// last sample when that spun, else null. A new worker on the lane starts afresh.</summary>
    public double? Sample(int lane, object worker, TimeSpan cpu, TimeSpan at, MutantTicks? ticks)
    {
        lock (gate)
        {
            double? spun = null;
            int? hot = ticks is { PerSecond: >= MinTicksPerSecond } t ? t.Mutant : null;
            if (last.TryGetValue(lane, out var prev) && ReferenceEquals(prev.Worker, worker) && at > prev.At)
            {
                var cores = (cpu - prev.Cpu) / (at - prev.At);
                if (cores >= ThresholdCores && hot is { } mutant && prev.Hot == mutant)
                {
                    spins.Add((lane, prev.At, at));
                    spun = cores;
                }
            }

            last[lane] = (worker, cpu, at, hot);
            return spun;
        }
    }

    /// <summary>Whether a lane other than <paramref name="lane"/> spun at any time between <paramref name="from"/> and
    /// <paramref name="to"/>.</summary>
    public bool BesideSpin(int lane, TimeSpan from, TimeSpan to)
    {
        lock (gate)
        {
            return spins.Exists(s => s.Lane != lane && s.From < to && s.To > from);
        }
    }
}

/// <summary>How fast a worker's active mutant's own code ran lately: <see cref="PerSecond"/> ticks a second of
/// <see cref="Mutant"/> (#854).</summary>
internal readonly record struct MutantTicks(int Mutant, double PerSecond);

/// <summary>How fast a worker's active mutant's code ran, from its <see cref="WorkerProtocol.TicksPrefix"/> lines
/// (#854): the count between the last two lines of the same mutant, over the worker's own clock. Read by the run's
/// reader and the spin watch on different threads.</summary>
internal sealed class TickRate
{
    private readonly Lock gate = new();
    private (int Mutant, long Ms, long Ticks)? last;
    private (MutantTicks Rate, long At)? latest;

    /// <summary>Reads one line's <paramref name="reading"/>, received at <paramref name="now"/> on the reader's clock.
    /// </summary>
    public void Read((int Mutant, long Ms, long Ticks) reading, long now)
    {
        lock (gate)
        {
            if (last is { } p && p.Mutant == reading.Mutant && reading.Ms > p.Ms)
            {
                latest = (new MutantTicks(
                    reading.Mutant,
                    (reading.Ticks - p.Ticks) * 1000.0 / (reading.Ms - p.Ms)), now);
            }
            else if (last is { } q && q.Mutant != reading.Mutant)
            {
                latest = null;
            }

            last = reading;
        }
    }

    /// <summary>Forgets every reading: a new run starts.</summary>
    public void Reset()
    {
        lock (gate)
        {
            last = null;
            latest = null;
        }
    }

    /// <summary>The latest rate, when it was read no more than <paramref name="maxAgeMs"/> before
    /// <paramref name="now"/>; null otherwise, as once a run has ended.</summary>
    public MutantTicks? Fresh(long now, long maxAgeMs)
    {
        lock (gate)
        {
            return latest is { } l && now - l.At <= maxAgeMs ? l.Rate : null;
        }
    }
}
