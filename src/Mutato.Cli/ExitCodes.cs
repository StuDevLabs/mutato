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
    /// verdict colour and the exit code read, so the two cannot disagree. <paramref name="basis"/>
    /// picks the score (#575). An empty denominator is never below break: on the covered basis a
    /// run with no covered mutants (Killed + Survived = 0) has a 0% that measures nothing — the
    /// summary says "no covered mutants" rather than "below break" — and failing CI on it would
    /// fail every run whose scope held nothing a test reaches (a --since diff touching only
    /// uncovered lines, a --filter on dead code). On the all-mutants basis those uncovered
    /// mutants are the measurement, as in Stryker, so only an empty scope passes.</summary>
    public static bool IsBelowBreak(
        int killed, int survived, int noCoverage, int? thresholdBreak, ScoreBasis basis = ScoreBasis.Covered) =>
        thresholdBreak is { } b && ScoreBases.Of(basis, killed, survived, noCoverage) is (var score, true)
        && score < b;

    /// <summary>The exit code for a run that reached the report. An abort wins over the gate:
    /// a partial score says nothing about whether the full run would have cleared it.</summary>
    public static int ForReport(
        RunOutcome outcome, bool aborted, int? thresholdBreak, ScoreBasis basis = ScoreBasis.Covered) =>
        aborted ? Aborted
            : IsBelowBreak(outcome.Killed, outcome.Survived, outcome.NoCoverage, thresholdBreak, basis) ? BelowBreak
                : Completed;
}
