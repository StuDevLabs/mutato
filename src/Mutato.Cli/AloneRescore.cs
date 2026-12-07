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
/// A timeout beside other lanes is the other case (#854): a neighbour's mutant can make it. Aspire's CdkBootstrap tests
/// wait up to 10 s on a machine-wide named mutex (<c>Global\</c>) that two neighbours' mutants never release, and an
/// equivalent mutant (a <c>Flush()</c> inside a <c>using</c>, 0.55 s alone) was killed by timeout; DedicatedThreadPool's
/// mutants that stop its workers parking spin about four cores each, and starve every lane. A cooperative timeout is
/// requeued once to the tail of the sweep first, which moves it past a squeeze that passes, and is held when that
/// second reading times out too beside other lanes, since the neighbour can still be there. A kill a deadline guard ended
/// (a <see cref="Mutato.MutationTimeoutException"/>) is a timeout by another name, and is held at once.
/// </para>
/// <para>
/// A timeout or hard kill while another lane's worker spun the CPU (<see cref="SpinWatch"/>) is held whatever the
/// worker's exit code, at once, read first, and read even once the streak below has stopped the re-score: the spin is
/// evidence a neighbour did it, which the rest lack.
/// </para>
/// <para>
/// A suite of genuine hangs (Fluid's hundreds) would pay a run alone for each, so the re-score goes most doubtful first
/// (no test started, then the least margin over its tests' own time) and stops once <see cref="StreakToStop"/> in a row
/// hang again alone (hard-killed or timed out). The rest keep the kill they were read with, and are counted.
/// </para>
/// </summary>
internal static class AloneRescore
{
    /// <summary>Held kills in a row that hang again alone before the re-score stops: the suite's hangs are real,
    /// and those left, each with more margin than the last, keep their reading.</summary>
    public const int StreakToStop = 5;

    /// <summary>Whether a warm hard kill is held for a reading alone. <paramref name="started"/>: a test of the run
    /// started (only known with <paramref name="prg"/>). <paramref name="contended"/>: other warm lanes ran beside
    /// it. <paramref name="besideSpin"/>: another lane's worker spun the CPU while it ran (#854), which can end a run
    /// any way, a crash of the worker's own included.</summary>
    public static bool HoldsHardKill(int? exitCode, bool prg, bool started, bool contended, bool besideSpin = false)
    {
        if (besideSpin)
        {
            return true;
        }

        if (exitCode is { } code && code != WarmHostLoop.OverstayExitCode && !Orchestrator.KilledFromOutside(code))
        {
            return false;
        }

        return (prg && !started) || contended;
    }

    /// <summary>Whether a warm timeout is held for a reading alone (#854): <paramref name="cancelled"/> a cooperative
    /// timeout, on its second reading (<paramref name="requeuedBefore"/>: the first is requeued instead), or else a kill
    /// a deadline guard ended. Only when <paramref name="contended"/>: other warm lanes ran beside it. With one lane,
    /// nothing but the mutant and the suite ran, so the timeout stands as it did. <paramref name="besideSpin"/>: another
    /// lane's worker spun the CPU while it ran, so it is held on its first reading, since a requeue can land beside the
    /// same spin.</summary>
    public static bool HoldsTimeout(bool cancelled, bool requeuedBefore, bool contended, bool besideSpin = false) =>
        besideSpin || contended && (requeuedBefore || !cancelled);

    /// <summary>The order held kills are read alone in: beside another lane's spin first (#854), then no test started,
    /// then the least <paramref name="margin"/> (how many times its tests' own time the limit that ended it allowed, 0
    /// when unknown), so the re-score reaches the kills a busy machine most likely caused before it can stop.</summary>
    public static IOrderedEnumerable<T> MostDoubtfulFirst<T>(IEnumerable<T> held, Func<T, bool> besideSpin,
        Func<T, bool> noTest, Func<T, int> margin, Func<T, int> id) =>
        held.OrderByDescending(besideSpin).ThenByDescending(noTest).ThenBy(margin).ThenBy(id);
}

/// <summary>What the alone re-score held and how it came out (#858, #854). <paramref name="Held"/>: timeout kills held
/// back, <paramref name="TimedOut"/> of them timeouts (twice, or a deadline guard's kill) and the rest hard kills,
/// <paramref name="NoTest"/> of those with no test of their own started; <paramref name="Spun"/> of all of them while
/// another lane's worker spun the CPU (<see cref="SpinWatch"/>). Read alone: <paramref name="Survived"/>
/// (flipped), <paramref name="TestKilled"/> (a test failed), <paramref name="HungAgain"/> (hard-killed, timed out or
/// ended by a deadline guard again), <paramref name="Unscored"/> (no test started there either, or the run stopped
/// first). <paramref name="Kept"/>: not read alone, once <see cref="AloneRescore.StreakToStop"/> in a row hung again, so
/// scored as first read.</summary>
public readonly record struct AloneRescoreTally(int Held, int NoTest, int Survived, int TestKilled, int HungAgain,
    int Unscored, int Kept, int TimedOut = 0, int Spun = 0)
{
    public AloneRescoreTally Plus(AloneRescoreTally o) => new(Held + o.Held, NoTest + o.NoTest, Survived + o.Survived,
        TestKilled + o.TestKilled, HungAgain + o.HungAgain, Unscored + o.Unscored, Kept + o.Kept, TimedOut + o.TimedOut,
        Spun + o.Spun);

    internal string Outcome =>
        $"{Survived} survived, {TestKilled} killed by a failing test, {HungAgain} hung again"
        + (Unscored > 0
            ? $", {Unscored} left unscored (no test of theirs started alone either, or the run stopped)"
            : "")
        + (Kept > 0
            ? $"; {Kept} not re-scored, after {AloneRescore.StreakToStop} in a row hung again alone, kept their kill"
            + (Spun > 0 ? " (none of them beside a spin)" : "")
            : "");

    /// <summary>The summary's trust row lead: how many were held, and how many of them flipped.</summary>
    internal string Lead => $"{Held} timeout kill(s) re-scored alone, {Survived} flipped to survived";

    /// <summary>What was held: hard kills, the ones with no test started among them, and timeouts. A kind with none
    /// held isn't named.</summary>
    internal string Kinds
    {
        get
        {
            var hard = Held - TimedOut;
            var kinds = new List<string>();
            if (hard > 0)
            {
                kinds.Add($"{hard} hard-killed" + (NoTest > 0 ? $" ({NoTest} before any test of theirs started)" : ""));
            }
            if (TimedOut > 0)
            {
                kinds.Add($"{TimedOut} timed out or ended by a deadline guard");
            }
            var all = string.Join(", ", kinds);
            return Spun > 0 ? $"{all} ({Spun} of them while another lane's mutant spun the CPU)" : all;
        }
    }

    /// <summary>The summary's trust row, after its lead.</summary>
    internal string Row =>
        $"{Kinds}, beside other lanes, where a busy machine or a neighbour's mutant can end a run; "
        + $"each was read again on one lane: {Outcome}";

    /// <summary>The HTML report's trust note.</summary>
    internal string Note =>
        $"{Held:N0} warm run(s) ended in a way a busy machine or a neighbour's mutant can cause: {Kinds}, while other "
        + "lanes ran. A suite whose tests start or call databases or containers, wait on a machine-wide lock, or share "
        + "cores with a mutant that spins does this when several lanes run them at once. None was scored from that run: "
        + $"each was run again on one lane once nothing else ran, and its verdict comes from there: {Outcome}.";
}
