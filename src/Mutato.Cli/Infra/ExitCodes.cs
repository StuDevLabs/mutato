namespace Mutato.Cli.Infra;

// What a mutate run's exit code means — the table `--help`, the README and the docs
// site print. Survivors alone are never a failure: they are the normal output of mutation
// testing, so a completed run exits 0 unless the user asked for a gate (thresholds.break or
// --threshold-break). Each non-zero code has exactly one meaning, so a CI step can tell "the
// score is too low" from "mutato could not say".
internal static class ExitCodes
{
    /// <summary>The run completed (and cleared thresholds.break, if one is set).</summary>
    public const int Completed = 0;

    /// <summary>No trustworthy result: a red or empty baseline, a build or instrumentation
    /// failure, a bad flag or config. Nothing was scored, or nothing scored can be believed.</summary>
    public const int NoResult = 1;

    /// <summary>The score came in below thresholds.break, on a diff even with one mutant excused.</summary>
    public const int BelowBreak = 2;

    /// <summary>Aborted with Ctrl-C; whatever was scored is reported as partial results.</summary>
    public const int Aborted = 130;

    /// <summary>Does this score fail the break gate? The ONE comparison both the summary's
    /// verdict colour and the exit code read, so the two cannot disagree. The mutation score
    /// counts NoCoverage as survived (matching Stryker / mutation-testing-elements), so an
    /// empty scope passes unmeasured while a scope of only uncovered mutants scores 0%.
    /// <para>Unless mutants <paramref name="leftOut"/> of the score (unverified survivors, unconfirmed kills) are all
    /// there is: they are covered, and a run made only of those measured nothing it stands behind. It fails a positive
    /// break and says why (<see cref="LeftOutOnly"/>).</para>
    /// <para>On a diff (<paramref name="onDiff"/>, a <c>--since</c> run) one undetected mutant is excused: the score fails
    /// only if it would still be below the break with one more mutant killed. Many diffs hold a handful of mutants,
    /// where one survivor decides the score, and it may be an equivalent one. The same one is excused among mutants
    /// left out of the score when they are all there is, each being at worst a miss: two or more still fail.</para>
    /// </summary>
    public static bool IsBelowBreak(
        int killed, int survived, int noCoverage, int? thresholdBreak, int leftOut, bool onDiff)
    {
        if (thresholdBreak is not { } b)
        {
            return false;
        }
        int excused = onDiff ? 1 : 0;
        int denom = killed + survived + noCoverage;
        return denom > 0 ? 100.0 * Math.Min(killed + excused, denom) / denom < b : leftOut > excused && b > 0;
    }

    /// <summary>The run passes the break only because it is on a diff, where <see cref="IsBelowBreak"/> excuses one
    /// mutant: a pass that every view has to show as one.</summary>
    public static bool PassesByExcuse(
        int killed, int survived, int noCoverage, int? thresholdBreak, int leftOut, bool onDiff) =>
        onDiff && IsBelowBreak(killed, survived, noCoverage, thresholdBreak, leftOut, onDiff: false)
            && !IsBelowBreak(killed, survived, noCoverage, thresholdBreak, leftOut, onDiff: true);

    /// <summary>The score is unmeasured only because every mutant it would have counted is left out of it: what fails
    /// a positive break in <see cref="IsBelowBreak"/> with no score to show.</summary>
    public static bool LeftOutOnly(int killed, int survived, int noCoverage, int leftOut) =>
        leftOut > 0 && killed + survived + noCoverage == 0;
}
