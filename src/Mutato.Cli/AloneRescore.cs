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
    /// it.</summary>
    public static bool HoldsHardKill(int? exitCode, bool prg, bool started, bool contended)
    {
        if (exitCode is { } code && code != WarmHostLoop.OverstayExitCode && !Orchestrator.KilledFromOutside(code))
        {
            return false;
        }

        return (prg && !started) || contended;
    }

    /// <summary>Whether a hard kill read alone is still no verdict: no test of the mutant's own started, so nothing ran
    /// that could decide it, and it stays unscored. A worker that crashed on its own (a stack overflow's 134) before
    /// its first test is the mutant's doing, as in the sweep, and is scored.</summary>
    public static bool NoTestAlone(int? exitCode, bool prg, bool started) =>
        HoldsHardKill(exitCode, prg, started, contended: false);

    /// <summary>Whether a run read alone that did answer is no verdict: nothing failed and no test of the mutant's own
    /// ran (an under-run of all its tests, which the sweep scores Killed), or it timed out cooperatively before any
    /// started (only known with <paramref name="prg"/>). A test that failed, or a timeout in a test, decides it.</summary>
    public static bool AnsweredNoTest(RunResult r, bool prg, bool started) =>
        r.Failed == 0 && (r.Cancelled ? prg && !started : r.Ran == 0);

    /// <summary>Whether a hard kill read alone is a hang again, which counts toward <see cref="StreakToStop"/>: silent
    /// past its window or ceiling (no exit code yet), ended by the watchdog (87), or killed from outside. A crash of the
    /// worker's own (a stack overflow's 134) is the mutant's verdict but says nothing of whether the suite's hangs are
    /// real, so it breaks the run of them instead.</summary>
    public static bool IsHang(int? exitCode) => exitCode is not { } code
        || code == WarmHostLoop.OverstayExitCode || Orchestrator.KilledFromOutside(code);

    /// <summary>Whether held kills the re-score never read keep the kill they were first read with: only once
    /// <see cref="StreakToStop"/> in a row hung again alone, which says the suite's hangs are real. Not when the
    /// re-score had no worker to run them in, nor on an abort: nothing confirmed those kills, so they stay unscored.
    /// </summary>
    public static bool KeepsUnread(bool stoppedOnHangs, bool aborted) => stoppedOnHangs && !aborted;

    /// <summary>The order held kills are read alone in: no test started first, then the least
    /// <paramref name="margin"/> (how many times its tests' own time the limit that ended it allowed, 0 when unknown),
    /// so the re-score reaches the kills a busy machine most likely caused before it can stop.</summary>
    public static IOrderedEnumerable<T> MostDoubtfulFirst<T>(IEnumerable<T> held, Func<T, bool> noTest,
        Func<T, int> margin, Func<T, int> id) =>
        held.OrderByDescending(noTest).ThenBy(margin).ThenBy(id);
}

/// <summary>What the alone re-score held and how it came out (#858). <paramref name="Held"/>: hard kills held back,
/// <paramref name="NoTest"/> of them with no test of their own started. Read alone: <paramref name="Survived"/>,
/// <paramref name="TestKilled"/> (a test failed), <paramref name="HungAgain"/> (hard-killed or timed out again),
/// <paramref name="Unscored"/> (no test of theirs ran there either). <paramref name="Kept"/>: not read alone, once
/// <see cref="AloneRescore.StreakToStop"/> in a row hung again, so scored as first read. <paramref name="NotRead"/>:
/// not read alone because the run stopped or no worker started for them, so left unscored. Killed alone otherwise:
/// <paramref name="Crashed"/> (the worker crashed on its own), <paramref name="UnderRan"/> (some of its tests didn't
/// run, the conservative kill).</summary>
public readonly record struct AloneRescoreTally(int Held, int NoTest, int Survived, int TestKilled, int HungAgain,
    int Unscored, int Kept, int NotRead = 0, int Crashed = 0, int UnderRan = 0)
{
    public AloneRescoreTally Plus(AloneRescoreTally o) => new(Held + o.Held, NoTest + o.NoTest, Survived + o.Survived,
        TestKilled + o.TestKilled, HungAgain + o.HungAgain, Unscored + o.Unscored, Kept + o.Kept, NotRead + o.NotRead,
        Crashed + o.Crashed, UnderRan + o.UnderRan);

    /// <summary>The held kills that ran again alone.</summary>
    public int Read => Held - Kept - NotRead;

    private bool AllRead => Read == Held;

    internal string Outcome =>
        $"{Survived} survived, {TestKilled} killed by a failing test, {HungAgain} hung again"
        + (Crashed > 0 ? $", {Crashed} crashed the worker" : "")
        + (UnderRan > 0 ? $", {UnderRan} killed as some of its tests didn't run" : "")
        + (Unscored > 0 ? $", {Unscored} left unscored (no test of theirs ran alone either)" : "")
        + (NotRead > 0 ? $"; {NotRead} not read alone (the run stopped, or no worker started), left unscored" : "")
        + (Kept > 0
            ? $"; {Kept} not re-scored, after {AloneRescore.StreakToStop} in a row hung again alone, kept their kill"
            : "");

    /// <summary>The summary's lead: how many were held, and how many of them ran again.</summary>
    internal string Lead =>
        AllRead ? $"{Held} hard kill(s) re-scored alone" : $"{Held} hard kill(s) held, {Read} re-scored alone";

    /// <summary>The summary's trust row, after its lead.</summary>
    internal string Row =>
        $"{NoTest} with no test of theirs started, the rest beside other lanes, where a busy machine can end a run; "
        + (AllRead ? "each was read again on one lane: " : $"{Read} of them were read again on one lane: ") + Outcome;

    /// <summary>The HTML report's trust note.</summary>
    internal string Note =>
        $"{Held:N0} warm run(s) were hard-killed in a way a busy machine can cause: {NoTest:N0} before any test of the "
        + "mutant's own started, the rest while other lanes ran. A suite whose tests start or call databases or "
        + "containers does this when several lanes run them at once. "
        + (AllRead
            ? "None was scored from that run: each was run again on one lane once nothing else ran, and its verdict "
                + $"comes from there: {Outcome}."
            : $"{Read:N0} of them were run again on one lane once nothing else ran, and their verdict comes from there: "
                + $"{Outcome}.");
}
