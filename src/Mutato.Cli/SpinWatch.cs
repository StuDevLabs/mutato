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

    private readonly Lock gate = new();
    private readonly Dictionary<int, (object Worker, TimeSpan Cpu, TimeSpan At)> last = new();
    private readonly List<(int Lane, TimeSpan From, TimeSpan To)> spins = new();

    /// <summary>The cores a worker spins at: <see cref="ShareMultiple"/> times what the coverage pass kept busy, at
    /// least <see cref="MinCores"/>.</summary>
    public double ThresholdCores
    {
        get;
    } = Math.Max(MinCores, ShareMultiple * Math.Max(0, suiteCores));

    /// <summary>Takes a sample of <paramref name="lane"/>'s <paramref name="worker"/>: the CPU it has used in all
    /// (<paramref name="cpu"/>) at <paramref name="at"/>, on the sweep's clock. Returns the cores it used since the
    /// lane's last sample when that spun, else null. A new worker on the lane starts afresh.</summary>
    public double? Sample(int lane, object worker, TimeSpan cpu, TimeSpan at)
    {
        lock (gate)
        {
            double? spun = null;
            if (last.TryGetValue(lane, out var prev) && ReferenceEquals(prev.Worker, worker) && at > prev.At)
            {
                var cores = (cpu - prev.Cpu) / (at - prev.At);
                if (cores >= ThresholdCores)
                {
                    spins.Add((lane, prev.At, at));
                    spun = cores;
                }
            }

            last[lane] = (worker, cpu, at);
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
