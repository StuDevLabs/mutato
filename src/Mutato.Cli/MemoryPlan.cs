namespace Mutato.Cli;

/// <summary>
/// What the run knows of its test processes' memory once the coverage pass has run, and how many warm lanes that
/// leaves room for (#609).
/// <para>
/// A cold run runs the whole suite in one process, as the coverage pass's first half does, so it is sized from that
/// pass's peak. A lane is sized from the same peak until a run has measured lanes, because nothing before the sweep
/// can say better: a lane runs one mutant's covering tests at a time, and a class that grows a process by itself grows
/// a lane the same way, within seconds. Fluid's <c>ForLoopUsageTests</c> compiles a template with Roslyn per test; its
/// coverage pass peaked at 3.5 GB, each of 8 lanes grew past 3 GB in the first seconds of the sweep, and a 14 GB run
/// was OOM-killed before any reading of the lanes could stop them. Which class it was can't be read off the coverage
/// pass, whose host runs thousands of cases at once (Fluid's xUnit v3 had 4,000 in flight), so the lanes attribute it
/// (<see cref="LaneMemory"/>) and the run history keeps it, with what a fresh lane grew to running one of its mutants,
/// for the next run to size from (<see cref="MemoryRecord"/>): a fresh Fluid lane grows by 3.4 GB on each mutant the
/// class covers, so the next run is cut as the first was.
/// </para>
/// <para>
/// The pass's peak overstates a lane where the suite's memory builds up over the whole pass (NodaTime: 1.1 GB, lanes
/// 0.7 GB; Kevlar: 0.75 GB, lanes 0.45 GB), so lanes are cut only where even that doesn't fit: the lanes at that size
/// beside one cold run, the one cold admission always lets through, within the budget. Kevlar's 8 lanes fit a 16 GB
/// limit with room to spare; NodaTime's keep 8 down to a 13 GB limit, and 7 under the 12 GB one that was OOM-killed.
/// A lane count from <c>-w</c> is kept and the note says it may not fit.
/// </para>
/// <para>
/// A lane can also keep what its tests leave behind: Fluid's loads every template it compiles into the default load
/// context, and one lane held 10 GB after a few hundred mutants. So a lane holding more than its share after a mutant
/// is replaced before the next (<see cref="LaneCeilingBytes"/>), as a drifting one is. What a lane keeps is therefore
/// not what the next run sizes its lanes from, nor is one mutant that grew its lane far (#643): sized at the most a
/// lane held, Parlot's runs after the first were cut from 6 lanes to 1, each kept more than the last, and none
/// recovered.
/// </para>
/// </summary>
/// <param name="LimitBytes">The memory the run's processes share (<see cref="MemoryLimit"/>).</param>
/// <param name="BudgetBytes"><see cref="ColdAdmission.MemoryShare"/> of it.</param>
/// <param name="OwnBytes">This process's working set, which shares the limit.</param>
/// <param name="LaneBytes">The largest a lane is expected to grow; 0 when unknown.</param>
/// <param name="ColdBytes">The largest a cold run is expected to grow; 0 when unknown.</param>
/// <param name="Lanes">The warm lanes to run.</param>
/// <param name="Requested">The lanes the run would have run without this plan.</param>
/// <param name="Heavy">The requested lanes at <see cref="LaneBytes"/> and one cold run don't fit the budget.</param>
/// <param name="Remembered">What the last run with this setup measured, if anything.</param>
internal sealed record MemoryPlan(
    long LimitBytes,
    long BudgetBytes,
    long OwnBytes,
    long LaneBytes,
    long ColdBytes,
    int Lanes,
    int Requested,
    bool Heavy,
    MemoryRecord? Remembered)
{
    /// <summary>A lane expected to grow this far is worth a note even when the lanes fit.</summary>
    public const long NoteAbove = 1L << 30;

    /// <summary>What cold admission counts a warm process at, at least, when the lanes don't fit at their expected
    /// size: a lane between mutants holds little, and grows too fast for its readings to warn of it.</summary>
    public long WarmFloor => Heavy ? LaneBytes : 0;

    /// <summary>What a lane may hold after a mutant before it is replaced: its share of the budget beside one cold run,
    /// and never less than a cold run, which runs the whole suite. A lane holding more has kept what its tests left
    /// behind; 0 when the plan has no sizes.</summary>
    public long LaneCeilingBytes => ColdBytes > 0 && Lanes > 0
        ? Math.Max(ColdBytes, (BudgetBytes - OwnBytes - ColdBytes) / Lanes)
        : 0;

    /// <summary>How many of <paramref name="slots"/> cold runs fit the budget at once with no lane beside them: what
    /// the cold tail runs on after the lanes drain. At least one, which cold admission always lets through; all of
    /// them when the plan has no sizes.</summary>
    public int ColdRunsAlone(int slots) => ColdBytes <= 0
        ? slots
        : (int)Math.Clamp((BudgetBytes - OwnBytes) / ColdBytes, 1, Math.Max(1, slots));

    /// <summary>Whether the plan cut the lane count.</summary>
    public bool Capped => Lanes < Requested;

    /// <param name="workers">The lanes the run would run.</param>
    /// <param name="workersSet">-w or the config set them: then they are kept.</param>
    /// <param name="passPeakBytes">The coverage worker's peak over the pass's first half: one whole suite, unmutated.
    /// </param>
    /// <param name="remembered">What the last run with this setup measured, or null.</param>
    public static MemoryPlan Size(int workers, bool workersSet, long limitBytes, long ownBytes, long passPeakBytes,
        MemoryRecord? remembered)
    {
        var budget = (long)(ColdAdmission.MemoryShare * limitBytes);
        var lane = Math.Max(passPeakBytes, remembered?.LaneBytes ?? 0);
        var cold = Math.Max(passPeakBytes, remembered?.ColdBytes ?? 0);

        bool Fits(int lanes) => (double)ownBytes + (double)lanes * lane + cold <= budget;

        var heavy = lane > 0 && cold > 0 && !Fits(workers);
        var lanes = workers;
        if (heavy && !workersSet)
        {
            while (lanes > 1 && !Fits(lanes))
            {
                lanes--;
            }
        }

        return new MemoryPlan(limitBytes, budget, ownBytes, lane, cold, lanes, workers, heavy, remembered);
    }

    /// <summary>The note before the sweep: when the lanes were cut, would have been but for <c>-w</c>, or are expected
    /// to grow past <see cref="NoteAbove"/>. Names the class the last run found growing its lanes, with the flag that
    /// leaves it out. Null otherwise.</summary>
    public string? Note()
    {
        if (!Heavy && LaneBytes < NoteAbove)
        {
            return null;
        }

        // A class is named only where last run's lanes set the size (#643): where the coverage pass does, a run
        // without the class would be cut the same, and the class is only the one that shared last run's growth.
        var laneFromRecord = Remembered is { LaneBytes: > 0 } r && r.LaneBytes >= LaneBytes;
        var cls = laneFromRecord && Remembered!.Heaviest is { Length: > 0 } c ? c : null;
        var why = laneFromRecord
            ? $"lanes grew to {Gb(LaneBytes)} last run" + (cls is null ? "" : $", running {cls}")
            : $"a test process grows to {Gb(LaneBytes)} running the suite";
        var budget = $"{Gb(BudgetBytes)} ({ColdAdmission.MemoryShare * 100:F0}% of the {Gb(LimitBytes)} limit)";
        var head = $"  memory    : {why};";
        var exclude = cls is null ? "" : $"--exclude-test-class {cls}";
        if (Capped)
        {
            return $"{head} {Lanes} warm lane{(Lanes == 1 ? "" : "s")}, not {Requested}, fit beside a cold run "
                + $"({Gb(ColdBytes)}) in {budget}"
                + (cls is null ? "" : Environment.NewLine + $"    a run without it can run more lanes: {exclude}");
        }

        return Heavy
            ? $"{head} {Requested} lanes and a cold run ({Gb(ColdBytes)}) may not fit in {budget} · fewer lanes (-w)"
                + (cls is null ? "" : $" or {exclude}") + " would"
            : $"{head} {Requested} lanes fit beside a cold run ({Gb(ColdBytes)}) in {budget}";
    }

    internal static string Gb(long bytes) => $"{bytes / (double)(1L << 30):F1} GB";
}

/// <summary>What cold admission projects its processes' memory at (#609): each lane at what it holds now, or more
/// where the lanes don't fit at their expected size (<see cref="MemoryPlan.WarmFloor"/>), each cold run at the largest
/// a cold run grows, the run's own process, and one more cold run, or one more warm process for a fresh worker's try
/// (#626).</summary>
internal static class MemoryProjection
{
    /// <param name="ownBytes">This process.</param>
    /// <param name="processes">The run's test processes now alive: whether each is a cold run, what it holds now, and
    /// the most it has held.</param>
    /// <param name="warmFloor">The least a warm process is counted at.</param>
    /// <param name="coldBytes">The largest a cold run grows: the most any has held, or the plan's size if larger. A
    /// cold run just started is small, so counting it as it is now would let a burst through before any had grown.
    /// </param>
    /// <param name="unstartedLanes">The sweep's lanes that haven't started yet (the cold phase starts first): each
    /// counts at <paramref name="laneBytes"/>, or the floor if larger. Counted by the sweep, not from the warm
    /// processes: a fresh worker trying a known killer is warm too, and running beside the lanes, not instead of one.
    /// </param>
    /// <param name="laneBytes">The plan's lane size.</param>
    /// <param name="nextWarm">The one more is a warm process, a fresh worker, at <paramref name="laneBytes"/> or the
    /// floor if larger: it runs a lane's few tests, not the suite.</param>
    public static long Project(long ownBytes, IEnumerable<(bool Cold, long Current, long Peak)> processes,
        long warmFloor, long coldBytes, int unstartedLanes = 0, long laneBytes = 0, bool nextWarm = false)
    {
        var warmSize = Math.Max(laneBytes, warmFloor);
        var total = ownBytes + (nextWarm ? warmSize : coldBytes) + (long)Math.Max(0, unstartedLanes) * warmSize;
        foreach (var (cold, current, peak) in processes)
        {
            total += cold ? Math.Max(peak, coldBytes) : Math.Max(current, warmFloor);
        }

        return total;
    }
}

/// <summary>
/// What the warm lanes grow to and which test class grows them (#609), read from the lanes themselves: a lane runs one
/// mutant's covering tests at a time, so what it holds before and after a mutant says what those tests grew it by.
/// <para>
/// The next run sizes every lane at what a fresh lane grows to running one mutant (<see cref="ReachBytes"/>), and only
/// once <see cref="NameAfter"/> mutants have grown a lane that far (#643). Not at the most a lane held: a lane also
/// keeps some of what each mutant leaves, which the lane ceiling deals with in the run (<see
/// cref="MemoryPlan.LaneCeilingBytes"/>), and one mutant can grow its lane far (Parlot: 2.2 to 8.8 GB, once in 7,612).
/// Sized at either, every lane of the next run was counted at 9 GB, which left one lane; that lane ran every mutant
/// and kept more, and the run after was cut the same way.
/// </para>
/// <para>
/// A growth of <see cref="GrowthBytes"/> or more counts against each class that covered the mutant, and the class named
/// is the one whose runs grew a lane most often, since a class that covers most of the code (a parser's tests) shares
/// every such run with the one that grows it, but also covers many that don't.
/// </para>
/// </summary>
internal sealed class LaneMemory
{
    /// <summary>A mutant that grew its lane by at least this much counts against its covering classes.</summary>
    public const long GrowthBytes = 256L << 20;

    /// <summary>A class is named only after this many runs that grew a lane, so one collection's timing can't; and a
    /// lane is sized at a growth only once this many mutants reached it, so one mutant can't.</summary>
    public const int NameAfter = 3;

    private readonly Dictionary<string, (int Runs, int Grew, long MostGrown)> classes = new(StringComparer.Ordinal);
    private readonly List<long> freshBytes = [];
    private readonly Dictionary<int, (long Reach, long Grown)> mutants = [];
    private long largestBytes;

    /// <summary>The most any lane has held.</summary>
    public long LargestBytes => Interlocked.Read(ref largestBytes);

    /// <summary>What a lane grows to running one mutant: what a fresh lane holds (the median over the run's workers)
    /// plus the growth <see cref="NameAfter"/> of its mutants reached, each counted once however often it ran. 0 before
    /// that many mutants, or without a fresh worker's reading.</summary>
    public long ReachBytes
    {
        get
        {
            lock (classes)
            {
                if (mutants.Count < NameAfter || freshBytes.Count == 0)
                {
                    return 0;
                }

                var fresh = freshBytes.Order().ToList();
                return fresh[(fresh.Count - 1) / 2] + mutants.Values.Select(v => v.Reach).OrderDescending()
                    .ElementAt(NameAfter - 1);
            }
        }
    }

    /// <summary>What a lane worker holds before its first mutant: a fresh lane's size. Read apart from the mutant's
    /// own reading, which a mutant moved on to another worker never gets.</summary>
    public void ObserveFresh(long bytes)
    {
        lock (classes)
        {
            freshBytes.Add(bytes);
        }
    }

    /// <param name="mutant">The mutant's id: one read again (a requeue, or a recheck in a fresh worker) counts once,
    /// at its larger growth, both toward a lane's size and toward its covering classes.</param>
    /// <param name="before">What the lane held before the mutant, and the most it had held by then.</param>
    /// <param name="after">What it held after, and the most it has held so far.</param>
    /// <param name="covering">The classes of the mutant's covering tests.</param>
    public void Observe(int mutant, (long Bytes, long PeakBytes) before, (long Bytes, long PeakBytes) after,
        IEnumerable<string> covering)
    {
        var size = Math.Max(after.Bytes, after.PeakBytes);
        var was = Interlocked.Read(ref largestBytes);
        while (size > was && Interlocked.CompareExchange(ref largestBytes, size, was) is var now && now != was)
        {
            was = now;
        }

        // The peak is the worker's since it was last reset, which the lanes do before each mutant where the platform
        // can (Worker.ResetPeak); where it can't, it is this mutant's only where it rose during it.
        var reached = after.PeakBytes > before.PeakBytes ? Math.Max(after.Bytes, after.PeakBytes) : after.Bytes;
        var reach = Math.Max(0, reached - before.Bytes);
        var grown = after.Bytes - before.Bytes;
        lock (classes)
        {
            var first = !mutants.TryGetValue(mutant, out var seen);
            var newlyGrew = grown >= GrowthBytes && (first || seen.Grown < GrowthBytes);
            mutants[mutant] = first ? (reach, grown) : (Math.Max(seen.Reach, reach), Math.Max(seen.Grown, grown));

            foreach (var cls in covering)
            {
                var (runs, grew, most) = classes.GetValueOrDefault(cls);
                classes[cls] = (runs + (first ? 1 : 0), grew + (newlyGrew ? 1 : 0),
                    grown >= GrowthBytes ? Math.Max(most, grown) : most);
            }
        }
    }

    /// <summary>The class whose runs grew a lane most often, and the most one of them grew it; null before
    /// <see cref="NameAfter"/> runs of any class have.</summary>
    public (string Class, long GrownBytes)? Heaviest()
    {
        lock (classes)
        {
            return classes
                .Where(kv => kv.Value.Grew >= NameAfter)
                .OrderByDescending(kv => (double)kv.Value.Grew / kv.Value.Runs)
                .ThenByDescending(kv => kv.Value.MostGrown)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => ((string, long)?)(kv.Key, kv.Value.MostGrown))
                .FirstOrDefault();
        }
    }

    /// <summary>The note after the sweep, when a class grew a lane by over <see cref="MemoryPlan.NoteAbove"/>: it, and
    /// the flag that leaves it out. Null otherwise.</summary>
    public string? Note() => Heaviest() is { } h && h.GrownBytes >= MemoryPlan.NoteAbove
        ? $"  memory    : {h.Class} grew a warm lane by up to {MemoryPlan.Gb(h.GrownBytes)} per mutant (lanes reached "
        + $"{MemoryPlan.Gb(LargestBytes)}); the next run sizes a lane at {MemoryPlan.Gb(ReachBytes)}, or its coverage "
        + $"pass's if larger · a run without it: --exclude-test-class {h.Class}"
        : null;
}

/// <summary>What one run measured of its test processes' memory, as the run history keeps it per setup (#609): what a
/// lane grows to running one mutant and the class that grew lanes most (<see cref="LaneMemory"/>), and the most a cold
/// run or the coverage pass held. Each run writes its own measurement over the last one's, so a size that no longer
/// holds lasts one run.</summary>
internal sealed record MemoryRecord(string Setup, string Heaviest, long LaneBytes, long ColdBytes, int SeenDay)
{
    /// <summary>Records kept, the most recently written first: setups differ per test project, framework and
    /// configuration.</summary>
    public const int MaxRecords = 32;

    /// <summary>What a run writes back: its own measurements, and what the last run measured of whatever this one
    /// didn't run. A run whose lanes or cold runs ran too little to be read (their verdicts reused) keeps those sizes,
    /// so the next run isn't sized from the coverage pass alone.</summary>
    /// <param name="lanes">What the lanes measured.</param>
    /// <param name="passPeakBytes">The coverage pass's first-pass peak.</param>
    /// <param name="coldMeasuredBytes">The most a cold run held, 0 when none ran.</param>
    public static MemoryRecord Observe(string setup, LaneMemory lanes, MemoryRecord? remembered, long passPeakBytes,
        long coldMeasuredBytes, int today)
    {
        var cold = Math.Max(passPeakBytes, coldMeasuredBytes > 0 ? coldMeasuredBytes : remembered?.ColdBytes ?? 0);
        return lanes.ReachBytes is var reach and > 0
            ? new MemoryRecord(setup, lanes.Heaviest()?.Class ?? "", reach, cold, today)
            : new MemoryRecord(setup, remembered?.Heaviest ?? "", remembered?.LaneBytes ?? 0, cold, today);
    }

    public static List<MemoryRecord> Fold(IEnumerable<MemoryRecord> before, MemoryRecord? observed, int today) =>
        before
            .Where(r => today - r.SeenDay <= RunHistory.RetainDays && r.Setup != observed?.Setup)
            .Prepend(observed)
            .OfType<MemoryRecord>()
            .OrderByDescending(r => r.SeenDay)
            .Take(MaxRecords)
            .ToList();
}
