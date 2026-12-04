using Mutato;

namespace Mutato.Cli;

// What a mutate run's exit code means (#394) — the table `--help`, the README and the docs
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

    /// <summary>The score came in below thresholds.break.</summary>
    public const int BelowBreak = 2;

    /// <summary>Aborted with Ctrl-C; whatever was scored is reported as partial results.</summary>
    public const int Aborted = 130;

    /// <summary>Does this score fail the break gate? The ONE comparison both the summary's
    /// verdict colour and the exit code read, so the two cannot disagree. The mutation score
    /// counts NoCoverage as survived (matching Stryker / mutation-testing-elements), so an
    /// empty scope passes unmeasured while a scope of only uncovered mutants scores 0%.
    /// <para>Unless <paramref name="unverified"/> survivors are all that is left (#682): they are out of the score,
    /// but they are covered mutants the tests didn't kill, and a run made only of those measured nothing it stands
    /// behind. It fails a positive break, as it did when they counted (a 0% score), and says why
    /// (<see cref="UnverifiedOnly"/>).</para></summary>
    public static bool IsBelowBreak(
        int killed, int survived, int noCoverage, int? thresholdBreak, int unverified = 0)
    {
        if (thresholdBreak is not { } b)
        {
            return false;
        }
        int denom = killed + survived + noCoverage;
        return denom > 0 ? 100.0 * killed / denom < b : unverified > 0 && b > 0;
    }

    /// <summary>The score is unmeasured only because every survivor it would have counted is unverified: what fails
    /// a positive break in <see cref="IsBelowBreak"/> with no score to show.</summary>
    public static bool UnverifiedOnly(int killed, int survived, int noCoverage, int unverified) =>
        unverified > 0 && killed + survived + noCoverage == 0;

    /// <summary>The exit code for a run that reached the report. An abort wins over the gate:
    /// a partial score says nothing about whether the full run would have cleared it.</summary>
    public static int ForReport(RunOutcome outcome, bool aborted, int? thresholdBreak) =>
        aborted ? Aborted
            : IsBelowBreak(outcome.Killed, outcome.Survived, outcome.NoCoverage, thresholdBreak,
                outcome.Unverified) ? BelowBreak
                : Completed;
}
