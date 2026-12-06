namespace Mutato.Cli;

/// <summary>
/// Warm readings that are no verdict until read again alone (#858). The scoring sweep holds such a mutant back, unscored,
/// and once every lane and cold run is done, it runs each again on one lane, where its verdict is decided. A reading
/// taken alone is what a busy machine can't fake.
/// <para>
/// A hard kill is the case so far. A suite whose tests talk to their own databases or containers puts its real work in
/// processes the lane sizing doesn't see. With eight lanes doing that at once, memorizer's tests that ask a container for
/// an embedding ran past their 1 s floor, 8x or more their baseline, and the worker's watchdog hard-killed 26 of 43 runs;
/// with one lane, 11 of those mutants survived and the rest were killed by a failing test. So no margin over a test's
/// own time tells a busy machine from a hang (the 2x the warm lanes measure on this box is CPU in the worker's own
/// process). Instead a hard kill is held when no test of the mutant's own started, since nothing ran that could decide
/// it, or when other lanes ran beside it. A worker that crashed on its own is the mutant's doing wherever it runs, so it
/// is never held.
/// </para>
/// <para>
/// A suite of genuine hangs (Fluid's hundreds) would pay a run alone for each, so the re-score goes most doubtful first
/// (no test started, then the least margin over its tests' own time) and stops once <see cref="StreakToStop"/> in a row
/// are hard-killed again alone. The rest keep the kill they were read with, and are counted.
/// </para>
/// </summary>
internal static class AloneRescore
{
    /// <summary>Hard kills in a row that hard-kill again alone before the re-score stops: the suite's hangs are real,
    /// and those left, each with more margin than the last, keep their reading.</summary>
    public const int StreakToStop = 5;

    /// <summary>Whether a warm hard kill is held for a reading alone. <paramref name="started"/>: a test of the run
    /// started (only known with <paramref name="prg"/>). <paramref name="contended"/>: other warm lanes ran beside
    /// it.</summary>
    public static bool HoldsHardKill(int? exitCode, bool prg, bool started, bool contended)
    {
        if (exitCode is { } code && code != WarmHostLoop.OverstayExitCode && !Orchestrator.KilledFromOutside(code))
        {
            return false;
        }

        return (prg && !started) || contended;
    }

    /// <summary>The order held kills are read alone in: no test started first, then the least
    /// <paramref name="margin"/> (how many times its tests' own time the limit that ended it allowed, 0 when unknown),
    /// so the re-score reaches the kills a busy machine most likely caused before it can stop.</summary>
    public static IOrderedEnumerable<T> MostDoubtfulFirst<T>(IEnumerable<T> held, Func<T, bool> noTest,
        Func<T, int> margin, Func<T, int> id) =>
        held.OrderByDescending(noTest).ThenBy(margin).ThenBy(id);
}

/// <summary>What the alone re-score held and how it came out (#858). <paramref name="Held"/>: hard kills held back,
/// <paramref name="NoTest"/> of them with no test of their own started. Read alone: <paramref name="Survived"/>,
/// <paramref name="TestKilled"/> (a test failed), <paramref name="HardKilled"/> (hard-killed again),
/// <paramref name="Unscored"/> (no test started there either, or the run stopped first). <paramref name="Kept"/>: not
/// read alone, once <see cref="AloneRescore.StreakToStop"/> in a row hard-killed again, so scored as first read.</summary>
public readonly record struct AloneRescoreTally(int Held, int NoTest, int Survived, int TestKilled, int HardKilled,
    int Unscored, int Kept)
{
    public AloneRescoreTally Plus(AloneRescoreTally o) => new(Held + o.Held, NoTest + o.NoTest, Survived + o.Survived,
        TestKilled + o.TestKilled, HardKilled + o.HardKilled, Unscored + o.Unscored, Kept + o.Kept);

    internal string Outcome =>
        $"{Survived} survived, {TestKilled} killed by a failing test, {HardKilled} hard-killed again"
        + (Unscored > 0
            ? $", {Unscored} left unscored (no test of theirs started alone either, or the run stopped)"
            : "")
        + (Kept > 0
            ? $"; {Kept} not re-scored, after {AloneRescore.StreakToStop} in a row hard-killed again alone, kept their kill"
            : "");

    /// <summary>The summary's trust row, after its lead.</summary>
    internal string Row =>
        $"{NoTest} with no test of theirs started, the rest beside other lanes, where a busy machine can end a run; "
        + $"each was read again on one lane: {Outcome}";

    /// <summary>The HTML report's trust note.</summary>
    internal string Note =>
        $"{Held:N0} warm run(s) were hard-killed in a way a busy machine can cause: {NoTest:N0} before any test of the "
        + "mutant's own started, the rest while other lanes ran. A suite whose tests start or call databases or "
        + "containers does this when several lanes run them at once. None was scored from that run: each was run again "
        + $"on one lane once nothing else ran, and its verdict comes from there: {Outcome}.";
}
