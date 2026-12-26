using Mutato.Cli.Coverage;
using Mutato.Cli.Infra;
using Mutato.Cli.Records;
using Mutato.Cli.Verdicts;
using XenoAtom.Ansi;

namespace Mutato.Cli.Presentation;

/// <summary>
/// Everything the end-of-run summary shows, precomputed by the orchestrator so
/// each RunUi can render it its own way (colored ledger live, plain text piped).
/// </summary>
internal sealed record RunSummary(
    int Scored, int Killed, int TimeoutCoop, int TimeoutHard, int Survived, int NoCoverage,
    double Score, int? ThresholdBreak, int? ThresholdHigh,
    int Workers, int Respawns, int WarmCovered, long MsPerMutant, int Cold,
    double BuildS, double CoverageS, double WarmS, double ColdS, double TotalS,
    int HardUnguarded, int HardGuarded,
    int DataKilled, int DataDenom,
    double AuditS, int AuditSampled, int AuditDiverged, int AuditFlaky,
    bool? SuiteIdempotent, int FirstTouchFound, int FirstTouchRerouted,
    int CandidatesCollected, int CandidatesKept, int CandidateFilesReverted,
    string? HtmlPath,
    bool Aborted = false,
    // The files holding the most NoCoverage mutants, most first (RunOutcome.UntestedByFile).
    IReadOnlyList<(string File, int Count)>? Untested = null,
    // Survivors the HTML report folds into per-file fluent-return groups.
    int FluentGrouped = 0,
    // Survivors the HTML report folds into one row per table of repeated calls.
    int TableGrouped = 0,
    // The coverage pass's seconds when that made the default recheck skip itself, else 0.
    double RecheckSkippedS = 0,
    // Survivors not verified: first touch, left warm over the reroute budget; not in Survived or the score.
    int Unverified = 0,
    // A non-idempotent suite's failures, when they stay in a class or two.
    RecheckLeak? Leak = null,
    // Warm runs hard-killed with no test running, when every warm run was: no score.
    int SystemicHardKills = 0,
    // Timeout kills held back as no verdict and re-scored alone.
    AloneRescoreTally Alone = default,
    UnstableTally? Unstable = null,
    // Kills a deadline guard made by stopping a wait: a failing test, but a timeout by another name.
    int TimeoutGuard = 0,
    // Kills the alone pass stopped before reading again; not in Killed or the score.
    int Unconfirmed = 0,
    // How many of those only a test that also fails with no mutant active made.
    int UnconfirmedByUnstable = 0,
    // What a --since run was compared with: its score covers only the changed lines. Null for any other run.
    DiffScope? Diff = null,
    // Wall seconds spent in serial post-cold rechecks (alone, shared-failure, unstable, snapshot).
    double RecheckS = 0)
{
    /// <summary>The covered mutants the score leaves out.</summary>
    public int LeftOut => Unverified + Unconfirmed;

    /// <summary>Whether the score fails the break gate, by the comparison the exit code makes. An aborted run isn't put to
    /// the gate, so it is excused nothing: its partial score is below the break or it isn't.</summary>
    public bool BelowBreak =>
        ExitCodes.IsBelowBreak(Killed, Survived, NoCoverage, ThresholdBreak, LeftOut, Diff is not null && !Aborted);

    /// <summary>What to say beside the score of a run that is below its break and passes only because a diff excuses
    /// one mutant; null for any other run, an aborted one and one with no score to trust among them.</summary>
    public string? BreakExcused =>
        Aborted || SystemicHardKills > 0
            || !ExitCodes.PassesByExcuse(Killed, Survived, NoCoverage, ThresholdBreak, LeftOut, Diff is not null)
            ? null
            : $"below break ({ThresholdBreak}%), one "
                + (ExitCodes.LeftOutOnly(Killed, Survived, NoCoverage, LeftOut) ? "unscored mutant" : "miss")
                + " excused on a diff";

    /// <summary>Kills by timeout of any kind: cooperative, hard and a deadline guard's.</summary>
    public int Timeouts => TimeoutCoop + TimeoutHard + TimeoutGuard;

    /// <summary>What the score line says instead of a number when every warm run was hard-killed with no test running.
    /// </summary>
    internal string SystemicNote => SystemicNoteFor(SystemicHardKills);

    /// <summary><see cref="SystemicNote"/> for a run it is true of, for the reports; null for one that gives a score.</summary>
    internal string? NoScore => SystemicHardKills > 0 ? SystemicNote : null;

    /// <summary><see cref="SystemicNote"/> for <paramref name="hardKills"/> such runs: the HTML report says it too.</summary>
    internal static string SystemicNoteFor(int hardKills) =>
        $"no score: all {hardKills} warm run(s) were hard-killed with no test running, in set-up or teardown";
}

/// <summary>
/// The summary ledger: a label column where both
/// outcomes and phases are right-scaled bar charts — numbers in aligned columns,
/// bar length carries the proportion, phases carry their share of the wall — so
/// "where did the mutants land" and "where did the time go" are one-glance reads.
/// Colors: outcome stays semantic (green/red/grey), phases use a separate cool
/// palette (blue/teal/violet) so the two charts can't be confused. Per-mutant
/// detail lives in the HTML report, not here.
/// </summary>
internal static class SummaryRenderer
{
    private const string Green = "green";
    private const string Red = "red";
    private const string Gold = "gold";
    private const string Grey = "#8a8a8a";
    private const string Blue = "#6ca0f0";
    private const string Teal = "#37c0c0";
    private const string Violet = "#b58cff";

    public static IEnumerable<string> Render(RunSummary s, bool color)
    {
        yield return $"  {Label(color, "score")}     {ScoreText(s, color)}";
        foreach (var (label, body) in HeadRows(s, color))
        {
            yield return Row(color, label, body);
        }
        yield return "";
        double omax = OutcomeMax(s);
        yield return $"  {Label(color, "mutants")}   {C(color, Green, "✓ killed")}    {s.Killed,5}  {Scaled(color, Green, s.Killed, omax, 24, pad: true)}{C(color, "dim", TimeoutNote(s))}";
        if (s.Unconfirmed > 0)
        {
            yield return $"            {C(color, Gold, "◌ unconfirmed")} {s.Unconfirmed,3}  {Scaled(color, Gold, s.Unconfirmed, omax, 24, pad: true)}{C(color, "dim", " kills not read again alone, not in the score")}";
        }
        yield return $"            {C(color, Red, "✗ survived")}  {s.Survived,5}  {Scaled(color, Red, s.Survived, omax, 24)}";
        if (s.Unverified > 0)
        {
            yield return $"            {C(color, Gold, "◌ unverified")} {s.Unverified,4}  {Scaled(color, Gold, s.Unverified, omax, 24, pad: true)}{C(color, "dim", " first touch, not in the score")}";
        }
        yield return $"            {C(color, Grey, "○ no-cover")}  {s.NoCoverage,5}  {Scaled(color, Grey, s.NoCoverage, omax, 24)}";
        yield return "";
        double pmax = Math.Max(
            Math.Max(s.BuildS, s.CoverageS),
            Math.Max(Math.Max(s.WarmS, s.AuditS), Math.Max(s.ColdS, s.RecheckS)));
        yield return $"  {Label(color, "phases")}    {C(color, "dim", "build")}     {s.BuildS,6:F1}s  {Scaled(color, Blue, s.BuildS, pmax, 24, pad: true)} {Share(s.BuildS, s.TotalS, color)}";
        yield return $"            {C(color, "dim", "coverage")}  {s.CoverageS,6:F1}s  {Scaled(color, Teal, s.CoverageS, pmax, 24, pad: true)} {Share(s.CoverageS, s.TotalS, color)}";
        yield return $"            {C(color, "dim", "warm")}      {s.WarmS,6:F1}s  {Scaled(color, Violet, s.WarmS, pmax, 24, pad: true)} {Share(s.WarmS, s.TotalS, color)}";
        if (s.ColdS > 0)
        {
            yield return $"            {C(color, "dim", "cold")}      {s.ColdS,6:F1}s  {Scaled(color, Grey, s.ColdS, pmax, 24, pad: true)} {C(color, "dim", "overlapped")}";
        }
        if (s.AuditSampled > 0)
        {
            yield return $"            {C(color, "dim", "audit")}     {s.AuditS,6:F1}s  {Scaled(color, Grey, s.AuditS, pmax, 24, pad: true)} {Share(s.AuditS, s.TotalS, color)}";
        }
        if (s.RecheckS >= 0.05)
        {
            yield return $"            {C(color, "dim", "rechecks")}  {s.RecheckS,6:F1}s  {Scaled(color, Grey, s.RecheckS, pmax, 24, pad: true)} {Share(s.RecheckS, s.TotalS, color)}";
        }
        yield return $"            {C(color, "dim", "wall")}      {C(color, "bold", $"{s.TotalS,6:F1}s")}";
        yield return "";
        foreach (var (label, body) in TailRows(s, color))
        {
            yield return Row(color, label, body);
        }
    }

    /// <summary>The longest outcome bar's count.</summary>
    internal static double OutcomeMax(RunSummary s) =>
        new[] { s.Killed, s.Unconfirmed, s.Survived, s.Unverified, s.NoCoverage }.Max();

    /// <summary>One ledger row: the label dimmed in a 10-column field, then its body.</summary>
    private static string Row(bool color, string label, string body) =>
        $"  {Label(color, label)}{new string(' ', 10 - label.Length)}{body}";

    /// <summary>The rows that qualify the score itself, directly under it: how much of the code no test
    /// reaches, and how much of the source survived instrumentation. Shared with the interactive results
    /// card, which draws the score its own way.</summary>
    internal static IEnumerable<(string Label, string Body)> HeadRows(RunSummary s, bool color)
    {
        // First, because it says what the score is a score of.
        if (s.Diff is { } diff)
        {
            yield return ("scope", Esc(color, diff.Label));
        }
        // The covered score alone hides how much no test reaches. Past UntestedShare, name where they are: a test
        // that reaches those files is the next step.
        if (UntestedPercent(s) is >= UntestedShare and var pct)
        {
            int all = s.Killed + s.Survived + s.LeftOut + s.NoCoverage;
            var top = (s.Untested ?? []).Take(3).Select(f => $"{Path.GetFileName(f.File)} {f.Count:N0}").ToList();
            int more = (s.Untested?.Count ?? 0) - top.Count;
            string where = top.Count == 0 ? ""
                : $" — {string.Join(", ", top)}{(more > 0 ? $", +{more} more file{(more > 1 ? "s" : "")}" : "")}";
            yield return ("untested", $"{C(color, Gold, $"{s.NoCoverage:N0} of {all:N0} mutants ({pct:F0}%)")} have no covering test{C(color, "dim", Esc(color, where))}");
        }
        // Directly under the score, and above everything else, because it says the score's
        // DENOMINATOR is short: the mutants below are what survived instrumentation, not
        // what the source holds. Silent when nothing was lost, which is the normal
        // run.
        if (s.CandidatesKept < s.CandidatesCollected)
        {
            int lost = s.CandidatesCollected - s.CandidatesKept;
            string reverts = s.CandidateFilesReverted > 0
                ? $", {s.CandidateFilesReverted} file(s) reverted whole"
                : "";
            yield return ("collected", $"{C(color, Gold, $"{s.CandidatesKept:N0} of {s.CandidatesCollected:N0}")} candidates were instrumented "
                       + C(
                           color,
                           "dim",
                           $"— {lost:N0} lost to compile-error recovery{reverts}; every count below is drawn from the {100.0 * s.CandidatesKept / s.CandidatesCollected:F1}% that survived"));
        }
        // Survivors left warm though they only run on first touch, over the reroute budget. Most such are really
        // killed, so they are left out of the score and named here, by it.
        if (s.Unverified > 0)
        {
            yield return ("untrusted", $"{C(color, Gold, RunOutcome.UnverifiedNote(s.Unverified))}"
                       + C(
                           color,
                           "dim",
                           " — left out of the score and the survivors; scope the run (--filter/--files) to decide them in a fresh process"));
        }
        // Kills the alone pass stopped before reading. A few are a busy machine's, so none is in the score.
        if (s.Unconfirmed > 0)
        {
            yield return ("untrusted", $"{C(color, Gold, RunOutcome.UnconfirmedNote(s.Unconfirmed, s.UnconfirmedByUnstable))}"
                       + C(
                           color,
                           "dim",
                           s.UnconfirmedByUnstable == s.Unconfirmed
                               ? " — left out of the score"
                               : " — left out of the score, since a busy machine can end a run too; scope the run (--filter/--files) with --workers 1 to decide them"));
        }
        // On a slow suite the default skips the second pass, and with it the first-touch scan, which is where
        // false survivors come from. It sits by the score it qualifies, with the flag that answers it. Only when
        // something survived: a kill is no false survivor.
        if (s.RecheckSkippedS > 0 && s.Survived > 0)
        {
            yield return ("recheck", $"{C(color, Gold, $"skipped (coverage pass {s.RecheckSkippedS:F0}s)")} — mutants that only run on first "
                       + $"touch may be among the {s.Survived:N0} survivors{C(color, "dim", $"; --recheck checks, for ~{s.RecheckSkippedS:F0}s more")}");
        }
    }

    /// <summary>The rows under the charts: hangs, the suite's trust findings, the isolation audit, the
    /// workers, pinned data and the report. Shared with the interactive results card.</summary>
    internal static IEnumerable<(string Label, string Body)> TailRows(RunSummary s, bool color)
    {
        if (s.TimeoutHard > 0)
        {
            // A hard-kill is a worker that stopped answering — past its measured time budget, or
            // crashed (a broken pipe counts too). What the detail names is whether the cooperative
            // envelope guard was armed.
            const string off = "envelope guard off: no covering test declared a Mutato.Testing budget";
            string detail = s.HardGuarded == 0 ? off
                : s.HardUnguarded == 0 ? "envelope guard armed but under its ceiling"
                    : $"{s.HardUnguarded} with the {off}; {s.HardGuarded} under its ceiling";
            yield return ("hangs", $"{s.TimeoutHard} hard-killed {C(color, "dim", $"({detail})")}");
        }
        // Before the isolation rows, because this one voids every warm verdict, not some.
        if (s.SystemicHardKills > 0)
        {
            yield return ("trust", $"{C(color, Red, "⚠ systemic: every warm run was hard-killed with no test running")} "
                + C(color, "dim", $"— all {s.SystemicHardKills} stuck in the suite's set-up or teardown (its fixtures, a "
                    + "container that won't start or stop), not on a mutant, so their kills are no result and the run gives "
                    + "no score; `dotnet test` on the suite shows whether its fixtures run"));
        }
        // Verdicts this run took from a second reading, alone, rather than from a timeout beside other lanes.
        if (s.Alone.Held > 0)
        {
            yield return ("trust", $"{C(color, Gold, s.Alone.Lead)} "
                + C(color, "dim", $"— {s.Alone.Row}"));
        }
        // Tests that can fail whatever the mutant does, and the flag that leaves them out.
        if (s.Unstable is { Kills: > 0 } unstable)
        {
            yield return ("trust", $"{C(color, Gold, $"⚠ {unstable.Lead}")} "
                + C(color, "dim", $"— of the {unstable.Kills:N0} mutant{(unstable.Kills == 1 ? "" : "s")} they killed that way, {unstable.Outcome}"
                    + (unstable.Exclude is { } exclude ? $" · {exclude}" : "")));
        }
        // Both isolation rows can invalidate everything above them, so they sit directly under the
        // outcome they qualify rather than down in the footnotes.
        if (s.SuiteIdempotent is false && s.Leak is { } leak)
        {
            yield return ("trust", $"{C(color, Gold, $"⚠ {leak.Tests} test(s) in {leak.Classes.Count} class(es) fail a second unmutated run")} "
                + C(
                    color,
                    "dim",
                    $"— the {leak.Mutants:N0} mutants they cover are the most at risk · --exclude-test-class {leak.Exclude}"));
        }
        else if (s.SuiteIdempotent is false)
        {
            yield return ("trust", $"{C(color, Red, "⚠ the suite is not idempotent in-process")} {C(color, "dim", "— a second unmutated run fails, so state accumulates and NO verdict here is reproducible")}");
        }
        else if (s.SuiteIdempotent is true && s.FirstTouchFound > 0)
        {
            yield return ("1st-touch", $"{s.FirstTouchFound} mutant(s) only run on first touch {C(color, "dim", s.FirstTouchRerouted == s.FirstTouchFound ? "— all rerouted to cold one-shot runs" : $"— {s.FirstTouchRerouted} rerouted cold, {s.FirstTouchFound - s.FirstTouchRerouted} left warm (over budget, verdicts unreliable{(s.Unverified > 0 ? "; their survivors are not in the score" : "")})")}");
        }
        if (s.AuditSampled > 0)
        {
            // A timing flip is a footnote, not a warning: it means the verdict was inferred from a
            // budget rather than observed, so it carries no information about leaked state.
            string flakyNote = s.AuditFlaky > 0 ? $" · {s.AuditFlaky} flipped on timing, not isolation" : "";
            yield return ("isolation", s.AuditDiverged > 0
                ? $"{C(color, Red, $"⚠ {s.AuditDiverged} of {s.AuditSampled}")} re-decided mutants changed verdict {C(color, "dim", $"on execution order alone — not reproducible; see the note below{flakyNote}")}"
                : $"{C(color, Green, "audit clean")} {C(color, "dim", $"· {s.AuditSampled} mutants re-decided in a second pass, no verdict changed{flakyNote}")}");
        }
        yield return ("workers", $"{s.Workers} warm lanes{(s.Respawns > 0 ? $" · {C(color, Gold, $"{s.Respawns} respawns")}" : "")} · {s.WarmCovered} mutants @ ~{s.MsPerMutant} ms · {s.Cold} cold");
        if (s.DataDenom > 0)
        {
            yield return ("data", $"{s.DataKilled}/{s.DataDenom} static-data entries pinned ({100.0 * s.DataKilled / s.DataDenom:F1}%, excluded from score)");
        }
        if (s.HtmlPath is { } hp)
        {
            yield return ("report", $"{Esc(color, hp)}{ReportSuffix(s, color)}");
        }
    }

    /// <summary>What follows the report path: how many survivors it holds.</summary>
    internal static string ReportSuffix(RunSummary s, bool color)
    {
        string grouped = (s.FluentGrouped > 0 ? $", {s.FluentGrouped} of them fluent returns grouped by file" : "")
            + (s.TableGrouped > 0 ? $", {s.TableGrouped} of them in repeated calls grouped by table" : "");
        string unverified = s.Unverified > 0 ? $" · {s.Unverified} unverified" : "";
        return s.Survived + s.Unverified > 0
            ? C(color, "dim", $" · {s.Survived} survivors inside{grouped}{unverified}")
            : "";
    }

    private static string Label(bool color, string text) => C(color, "dim", text);

    /// <summary>The NoCoverage share of all mutants at which the summary names the untested files.</summary>
    public const double UntestedShare = 10;

    internal static double UntestedPercent(RunSummary s)
    {
        // The mutants left out of the score are still mutants the tests reach.
        int all = s.Killed + s.Survived + s.LeftOut + s.NoCoverage;
        return all == 0 ? 0 : 100.0 * s.NoCoverage / all;
    }

    internal static (double Score, bool Measured) MeasuredScore(RunSummary s)
    {
        // Kills of runs stuck with no test running measure nothing, so there is no score to show.
        if (s.SystemicHardKills > 0)
        {
            return (0, false);
        }

        int denom = s.Killed + s.Survived + s.NoCoverage;
        return denom == 0 ? (0, false) : (100.0 * s.Killed / denom, true);
    }

    /// <summary>The score's colour (a markup colour name) and the verdict words beside it, empty when no
    /// threshold or condition has anything to say.</summary>
    internal static (string color, string verdict) ScoreStyle(RunSummary s)
    {
        var (score, measured) = MeasuredScore(s);
        // The same test the exit code applies (exit 2), so the colour and the code agree. An
        // abort exits 130 whatever the partial score, so its line names that code instead.
        bool below = s.BelowBreak;
        string exit = s.Aborted ? "partial, exit 130" : "exit 2";
        if (!measured)
        {
            // Red and no number, and the run exits 1, as one with an empty baseline does.
            if (s.SystemicHardKills > 0)
            {
                return (Red, s.Aborted ? $"{s.SystemicNote} · partial, exit 130" : $"{s.SystemicNote} · exit 1");
            }
            // Nothing to score but mutants left out of it is no pass, and the line says why.
            if (ExitCodes.LeftOutOnly(s.Killed, s.Survived, s.NoCoverage, s.LeftOut))
            {
                string why = RunOutcome.NoVerifiedScore(s.Unverified, s.Unconfirmed);
                return below ? (Red, $"below break ({s.ThresholdBreak}%) · {why} · {exit}")
                    : s.BreakExcused is { } unscored ? (Gold, $"{unscored} · {why}")
                        : ("dim", why);
            }
            return ("dim", s.Diff is null ? "no mutants" : "no scored mutants in the diff");
        }

        if (below)
        {
            return (Red, $"below break ({s.ThresholdBreak}%) · {exit}");
        }

        // It exits 0, but it is no clean pass: never the colour or the words of a score that cleared the break.
        if (s.BreakExcused is { } excused)
        {
            return (Gold, excused);
        }

        // The grades the HTML report and the JSON report's viewers read too, so every view colours a score alike.
        var (high, low) = ReportSchema.Thresholds(s.ThresholdHigh, s.ThresholdBreak);
        var color = score >= high ? Green : score >= low ? Gold : Red;
        return (s.ThresholdHigh, s.ThresholdBreak) switch
        {
            ({ } h, _) when score >= h => (color, $"at/above high ({h}%)"),
            ({ }, { }) => (color, "between thresholds"),
            ({ } h, null) => (color, $"below high ({h}%)"),
            // The one bar the run was given is cleared: a pass, not a warning.
            (null, { } b) => (color, $"at/above break ({b}%)"),
            // No thresholds set: the colour alone grades the score, with no words beside it.
            (null, null) => (color, ""),
        };
    }

    private static string ScoreText(RunSummary s, bool color)
    {
        var (scol, verdict) = ScoreStyle(s);
        // No verified score is no number at all; a 0.0% would read as measured (the results card shows none).
        var (score, measured) = MeasuredScore(s);
        if (ExitCodes.LeftOutOnly(s.Killed, s.Survived, s.NoCoverage, s.LeftOut) || s.SystemicHardKills > 0
            || (s.Diff is not null && !measured))
        {
            return C(color, scol, verdict);
        }
        string words = verdict.Length == 0 ? "" : $" · {C(color, scol, verdict)}";
        return $"{C(color, $"bold {scol}", $"{score:F1}%")}{words}";
    }

    private static string TimeoutNote(RunSummary s) =>
        s.Timeouts > 0 ? $" ({s.Timeouts} by timeout)" : "";

    private static string Share(double v, double total, bool color) =>
        C(color, "dim", total <= 0 ? "" : $"{100.0 * v / total,3:F0}%");

    private static string C(bool color, string style, string text) =>
        !color || text.Length == 0 ? text : $"[{style}]{text}[/]";

    private static string Esc(bool color, string text) => color ? AnsiMarkup.Escape(text) : text;

    /// <summary>Single bar scaled to the group max, with ⅛-cell partial-block precision.
    /// <paramref name="pad"/> right-pads with spaces to <paramref name="width"/> so a
    /// column after the bar stays aligned (padding lives outside the markup).</summary>
    private static string Scaled(bool color, string style, double v, double max, int width, bool pad = false)
    {
        int eighths = v <= 0 || max <= 0 ? 0 : Math.Max(1, (int)Math.Round(width * 8 * v / max));
        string bar = new string('█', eighths / 8) + (eighths % 8 > 0 ? "▏▎▍▌▋▊▉"[eighths % 8 - 1].ToString() : "");
        string tail = pad ? new string(' ', Math.Max(0, width - bar.Length)) : "";
        return (bar.Length > 0 ? C(color, style, bar) : "") + tail;
    }
}
