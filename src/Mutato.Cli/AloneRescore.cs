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
/// mutants that stop its workers parking spin about four cores each, and starve every lane. A cooperative timeout, and a
/// kill a deadline guard ended (a <see cref="Mutato.MutationTimeoutException"/>, a timeout by another name), is
/// requeued once to the tail of the sweep first, which moves it past a squeeze that passes, and is held when that
/// second reading ends the same way beside other lanes, since the neighbour can still be there.
/// </para>
/// <para>
/// A timeout or hard kill while another lane's mutant spun the CPU (<see cref="SpinWatch"/>) is held whatever the
/// worker's exit code, at once, read first, and read even once the streak below has stopped the re-score: the spin is
/// evidence a neighbour did it, which the rest lack.
/// </para>
/// <para>
/// A suite of genuine hangs (Fluid's hundreds) would pay a run alone for each, so the re-score goes most doubtful first
/// (no test started, then the least margin over its tests' own time) and stops once <see cref="StreakToStop"/> in a row
/// confirm their kill alone (<see cref="AloneStreak"/>). The rest keep the kill they were read with, and are counted.
/// </para>
/// </summary>
internal static class AloneRescore
{
    /// <summary>Held kills in a row that are killed again alone before the re-score stops: the suite's kills are real,
    /// and those left, each with more margin than the last, keep their reading.</summary>
    public const int StreakToStop = 5;

    /// <summary>What came of a requeued timeout's second reading, for the notes that count requeues (#320): kept, or
    /// held for a reading alone (<see cref="HoldsTimeout"/>).</summary>
    public const string AfterRequeue = "any that timed out or was ended by a deadline guard again kept its Killed on "
        + "that second reading, unless other lanes ran beside it and a test of its own had started: then a reading alone "
        + "decided it, or, if the alone pass stopped on a run of confirmed kills before reading it, it kept that Killed";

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
    /// timeout, or else a kill a deadline guard ended, on its second reading (<paramref name="requeuedBefore"/>: the first
    /// is requeued instead). Only when <paramref name="contended"/>: other warm lanes ran beside it. With one lane,
    /// nothing but the mutant and the suite ran, so the timeout stands as it did. <paramref name="besideSpin"/>: another
    /// lane's worker spun the CPU while it ran, so it is held on its first reading, since a requeue can land beside the
    /// same spin. Never a cooperative timeout before any test of its own started (<paramref name="noTestStarted"/>, only
    /// known with progress lines): read alone, that is no verdict (<see cref="AnsweredNoTest"/>), where its requeue's
    /// reading scores the hang Killed, as before #854.</summary>
    public static bool HoldsTimeout(bool cancelled, bool requeuedBefore, bool contended, bool besideSpin = false,
        bool noTestStarted = false) =>
        !(cancelled && noTestStarted) && (besideSpin || contended && requeuedBefore);

    /// <summary>Whether a deadline guard's kill is withdrawn and read again later in the sweep (#854), as a cooperative
    /// timeout is (#320): its first reading, beside other lanes (<paramref name="contended"/>), so a squeeze that passes
    /// decides it before any reading alone. Humanizer's held guard kills and overstays mostly failed a test once read
    /// again. With one lane no hold waits on a second reading, and the kill stands on its first, as before.</summary>
    public static bool RequeuesGuardKill(bool deadlineKill, bool requeuedBefore, bool contended) =>
        deadlineKill && !requeuedBefore && contended;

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

    /// <summary>Whether a hard kill read alone is a hang again, counted as hung again: silent past its window or
    /// ceiling (no exit code yet), ended by the watchdog (87), or killed from outside. A crash of the worker's own (a
    /// stack overflow's 134) is counted apart; both confirm the kill (<see cref="AloneStreak"/>).</summary>
    public static bool IsHang(int? exitCode) => exitCode is not { } code
        || code == WarmHostLoop.OverstayExitCode || Orchestrator.KilledFromOutside(code);

    /// <summary>Whether held kills the re-score never read keep the kill they were first read with: only once
    /// <see cref="StreakToStop"/> in a row were killed again alone, which says the suite's kills are real. Not when the
    /// re-score had no worker to run them in, nor on an abort: nothing confirmed those kills, so they stay unscored.
    /// Held kills beside another lane's spin are read whatever the streak (#854), so they are never among them.
    /// </summary>
    public static bool KeepsUnread(bool stoppedOnHangs, bool aborted) => stoppedOnHangs && !aborted;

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
/// another lane's worker spun the CPU (<see cref="SpinWatch"/>). Read alone: <paramref name="Survived"/> (flipped),
/// <paramref name="TestKilled"/> (a test failed), <paramref name="HungAgain"/> (hard-killed, timed out or ended by a
/// deadline guard again), <paramref name="Unscored"/> (no test of theirs ran there either). <paramref name="Kept"/>:
/// not read alone, once <see cref="AloneRescore.StreakToStop"/> in a row were killed again, so scored as first read.
/// <paramref name="NotRead"/>: not read alone because the run stopped or no worker started for them, so left unscored.
/// Killed alone otherwise: <paramref name="Crashed"/> (the worker crashed on its own), <paramref name="UnderRan"/> (some
/// of its tests didn't run, the conservative kill).</summary>
public readonly record struct AloneRescoreTally(int Held, int NoTest, int Survived, int TestKilled, int HungAgain,
    int Unscored, int Kept, int NotRead = 0, int Crashed = 0, int UnderRan = 0, int TimedOut = 0, int Spun = 0)
{
    public AloneRescoreTally Plus(AloneRescoreTally o) => new(Held + o.Held, NoTest + o.NoTest, Survived + o.Survived,
        TestKilled + o.TestKilled, HungAgain + o.HungAgain, Unscored + o.Unscored, Kept + o.Kept, NotRead + o.NotRead,
        Crashed + o.Crashed, UnderRan + o.UnderRan, TimedOut + o.TimedOut, Spun + o.Spun);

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
            ? $"; {Kept} not re-scored, after {AloneRescore.StreakToStop} in a row were killed again alone, kept their kill"
            + (Spun > 0 ? " (none of them beside a spin)" : "")
            : "");

    /// <summary>The summary's trust row lead: how many were held, how many of them ran again, and how many of those
    /// flipped.</summary>
    internal string Lead =>
        (AllRead ? $"{Held} kill(s) re-scored alone" : $"{Held} kill(s) held, {Read} re-scored alone")
        + $", {Survived} flipped to survived";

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

    private string ReadAgain =>
        AllRead ? "each was read again on one lane: " : $"{Read} of them were read again on one lane: ";

    /// <summary>Who of them ran beside other lanes: all of them, the ones a test of theirs started in, or none (one
    /// lane holds only the kills before any test started).</summary>
    private string BesideLanes(string beside) => NoTest == 0
        ? $", {beside}"
        : NoTest < Held ? $", the rest {beside}" : "";

    /// <summary>The summary's trust row, after its lead.</summary>
    internal string Row =>
        Kinds + BesideLanes("beside other lanes, where a busy machine or a neighbour's mutant can end a run")
        + $"; {ReadAgain}{Outcome}";

    /// <summary>The HTML report's trust note.</summary>
    internal string Note =>
        $"{Held:N0} warm run(s) ended in a way a busy machine or a neighbour's mutant can cause: {Kinds}"
        + BesideLanes("while other lanes ran") + ". "
        + (NoTest < Held
            ? "A suite whose tests start or call databases or containers, wait on a machine-wide lock, or share cores "
                + "with a mutant that spins does this when several lanes run them at once. "
            : "")
        + (AllRead
            ? "None was scored from that run: each was run again on one lane once nothing else ran, and its verdict "
                + $"comes from there: {Outcome}."
            : $"{Read:N0} of them were run again on one lane once nothing else ran, and their verdict comes from there: "
                + $"{Outcome}.");
}

/// <summary>The alone re-score's run of reads that confirmed the kill the sweep read (#858, #854): hung again, killed by
/// a failing test, crashed the worker, ended by a deadline guard, or under-ran. <see cref="AloneRescore.StreakToStop"/>
/// of them in a row stop the re-score. Only a survivor, or a read that stays unscored, breaks the run. #858 counted only
/// hangs, so on Humanizer, whose held kills mostly failed a test once read alone, the stop never fired and every held
/// kill was read (41 reads, 89 s). A kill beside another lane's spin neither counts nor breaks it: it is read whatever
/// the streak. Read from one lane, but counted atomically all the same.</summary>
internal sealed class AloneStreak
{
    private int run;

    /// <summary>Counts one read alone; true once <see cref="AloneRescore.StreakToStop"/> in a row have confirmed their
    /// kill.</summary>
    public bool Read(bool confirmed, bool exempt)
    {
        if (exempt)
        {
            return false;
        }

        if (!confirmed)
        {
            Interlocked.Exchange(ref run, 0);
            return false;
        }

        return Interlocked.Increment(ref run) >= AloneRescore.StreakToStop;
    }
}
