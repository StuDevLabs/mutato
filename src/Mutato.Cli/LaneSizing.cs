namespace Mutato.Cli;

/// <summary>
/// The default warm lane count, sized once the coverage pass has shown how much of its wall the suite
/// spends on CPU. A lane runs one test at a time. A suite whose tests compute keeps a core busy per lane,
/// so physical cores is the count (<see cref="CpuTopology"/>). A suite whose tests wait leaves most of each
/// core idle: Kevlar's 8 lanes kept 2.5 cores busy, because 9 of its tests wait on real delays, and 16
/// lanes took its wall from 237 to 173 s with no verdict changing consistently.
/// <para>
/// The coverage pass's CPU over its wall can only overstate how busy a lane gets: it includes recording
/// and first-touch JIT, and a suite that runs its tests side by side counts every one of them against one
/// wall. So a busy suite keeps its default count, and only a suite that waits gets more.
/// </para>
/// <para>
/// Capped at <see cref="MaxPerCore"/> times the default count and at the logical CPUs, because more lanes
/// mean more CPU pressure: at 16 lanes Kevlar's run reached 13.6 of 16 cores, and 24 was slower. Capped by
/// memory as the sweep runs (<see cref="Fits"/>), because a lane's size is only known once it has run. The
/// coverage worker can't stand in for it: on Kevlar it peaks at 1.7 GB, recording every hit, where a lane
/// stays under 0.5 GB.
/// </para>
/// </summary>
internal static class LaneSizing
{
    public const int MaxPerCore = 2;

    /// <summary>The lane count the suite's CPU use asks for, never below <paramref name="baseLanes"/>. Scaled from
    /// <paramref name="baseLanes"/>, not the machine's cores: it already respects the CPUs the run may use and
    /// keeps one for the orchestrator, so a busy suite keeps it even in a container given a few of many cores.</summary>
    /// <param name="baseLanes">The count before sizing, from <see cref="CpuTopology.DefaultWorkers()"/>: physical
    /// cores, or fewer when fewer CPUs are available.</param>
    /// <param name="physical">Physical cores, or null where they can't be read: then nothing changes, because
    /// <paramref name="baseLanes"/> is then logical CPUs less one, not a core count to scale.</param>
    /// <param name="logical">Logical CPUs available to the run.</param>
    /// <param name="suiteCpu">CPU the coverage worker used running the suite once.</param>
    /// <param name="suiteWall">The wall of that pass.</param>
    public static int CpuTarget(int baseLanes, int? physical, int logical, TimeSpan suiteCpu, TimeSpan suiteWall)
    {
        if (physical is not > 0 || suiteWall <= TimeSpan.Zero || suiteCpu <= TimeSpan.Zero)
        {
            return baseLanes;
        }

        var ceiling = Math.Min(MaxPerCore * baseLanes, logical);
        return Math.Max(baseLanes, (int)Math.Min(ceiling, baseLanes / (suiteCpu / suiteWall)));
    }

    /// <summary>Whether <paramref name="lanes"/> lanes fit beside <paramref name="coldFreeRuns"/> cold runs (the
    /// ones <see cref="ColdAdmission"/> holds only to the memory limit, not the budget, or more when more are running), if every process grows to the largest of its kind: a lane to
    /// the largest lane so far, a cold run to the largest of the run's processes so far, which is a cold run
    /// once one has grown, since it runs the whole suite.</summary>
    public static bool Fits(int lanes, long laneBytes, int coldFreeRuns, long coldBytes, long budgetBytes) =>
        laneBytes > 0 && coldBytes > 0 && (double)lanes * laneBytes + (double)coldFreeRuns * coldBytes <= budgetBytes;
}

/// <summary>How far a warm sweep may grow past the lanes it starts with: <see cref="Target"/> from
/// <see cref="LaneSizing.CpuTarget"/>, and what <see cref="LaneSizing.Fits"/> needs besides the sizes the sweep
/// measures as it runs. <see cref="ColdRunsLive"/> reads how many cold runs are running now: cold admission can
/// have let in more than <see cref="ColdFreeRuns"/> while fewer lanes ran, and those stay alive as lanes grow.</summary>
internal sealed record LaneGrowth(int Target, int ColdFreeRuns, long BudgetBytes, Func<int>? ColdRunsLive = null)
{
    /// <summary>The cold runs a projection must make room for: the unchecked ones, or more if more are running.</summary>
    public int ColdRuns => Math.Max(ColdFreeRuns, ColdRunsLive?.Invoke() ?? 0);
}
