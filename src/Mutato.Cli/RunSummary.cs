using XenoAtom.Ansi;

namespace Mutato.Cli;

/// <summary>
/// Everything the end-of-run summary shows, precomputed by the orchestrator so
/// each RunUi can render it its own way (colored ledger live, plain text piped).
/// </summary>
public sealed record RunSummary(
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
    bool Aborted = false);

/// <summary>
/// The summary ledger (E34, winning variant "bars"): a label column where both
/// outcomes and phases are right-scaled bar charts — numbers in aligned columns,
/// bar length carries the proportion, phases carry their share of the wall — so
/// "where did the mutants land" and "where did the time go" are one-glance reads.
/// Colors: outcome stays semantic (green/red/grey), phases use a separate cool
/// palette (blue/teal/violet) so the two charts can't be confused. Per-mutant
/// detail lives in the HTML report, not here.
/// </summary>
public static class SummaryRenderer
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
        // Directly under the score, and above everything else, because it says the score's
        // DENOMINATOR is short: the mutants below are what survived instrumentation, not
        // what the source holds (#238). Silent when nothing was lost, which is the normal
        // run.
        if (s.CandidatesKept < s.CandidatesCollected)
        {
            int lost = s.CandidatesCollected - s.CandidatesKept;
            string reverts = s.CandidateFilesReverted > 0
                ? $", {s.CandidateFilesReverted} file(s) reverted whole"
                : "";
            yield return $"  {Label(color, "collected")} {C(color, Gold, $"{s.CandidatesKept:N0} of {s.CandidatesCollected:N0}")} candidates were instrumented "
                       + C(
                           color,
                           "dim",
                           $"— {lost:N0} lost to compile-error recovery{reverts}; every count below is drawn from the {100.0 * s.CandidatesKept / s.CandidatesCollected:F1}% that survived");
        }
        yield return "";
        double omax = Math.Max(s.Killed, Math.Max(s.Survived, s.NoCoverage));
        yield return $"  {Label(color, "mutants")}   {C(color, Green, "✓ killed")}    {s.Killed,5}  {Scaled(color, Green, s.Killed, omax, 24, pad: true)}{C(color, "dim", TimeoutNote(s))}";
        yield return $"            {C(color, Red, "✗ survived")}  {s.Survived,5}  {Scaled(color, Red, s.Survived, omax, 24)}";
        yield return $"            {C(color, Grey, "○ no-cover")}  {s.NoCoverage,5}  {Scaled(color, Grey, s.NoCoverage, omax, 24)}";
        yield return "";
        double pmax = Math.Max(Math.Max(s.BuildS, s.CoverageS), Math.Max(Math.Max(s.WarmS, s.AuditS), s.ColdS));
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
        yield return $"            {C(color, "dim", "wall")}      {C(color, "bold", $"{s.TotalS,6:F1}s")}";
        yield return "";
        if (s.TimeoutHard > 0)
        {
            // A hard-kill is a worker that stopped answering — past its measured time budget, or
            // crashed (a broken pipe counts too). What the detail names is whether the cooperative
            // envelope guard was armed: "no budget baseline" read as "no timing baseline" (#436).
            const string off = "envelope guard off: no covering test declared a Mutato.Testing budget";
            string detail = s.HardGuarded == 0 ? off
                : s.HardUnguarded == 0 ? "envelope guard armed but under its ceiling"
                    : $"{s.HardUnguarded} with the {off}; {s.HardGuarded} under its ceiling";
            yield return $"  {Label(color, "hangs")}     {s.TimeoutHard} hard-killed {C(color, "dim", $"({detail})")}";
        }
        // Both #170 rows can invalidate everything above them, so they sit directly under the
        // outcome they qualify rather than down in the footnotes.
        if (s.SuiteIdempotent is false)
        {
            yield return $"  {Label(color, "trust")}     {C(color, Red, "⚠ the suite is not idempotent in-process")} {C(color, "dim", "— a second unmutated run fails, so state accumulates and NO verdict here is reproducible")}";
        }
        else if (s.SuiteIdempotent is true && s.FirstTouchFound > 0)
        {
            yield return $"  {Label(color, "1st-touch")} {s.FirstTouchFound} mutant(s) only run on first touch {C(color, "dim", s.FirstTouchRerouted == s.FirstTouchFound ? "— all rerouted to cold one-shot runs" : $"— {s.FirstTouchRerouted} rerouted cold, {s.FirstTouchFound - s.FirstTouchRerouted} left warm (over budget, verdicts unreliable)")}";
        }
        if (s.AuditSampled > 0)
        {
            // A timing flip is a footnote, not a warning: it means the verdict was inferred from a
            // budget rather than observed, so it carries no information about leaked state.
            string flakyNote = s.AuditFlaky > 0 ? $" · {s.AuditFlaky} flipped on timing, not isolation" : "";
            yield return s.AuditDiverged > 0
                ? $"  {Label(color, "isolation")} {C(color, Red, $"⚠ {s.AuditDiverged} of {s.AuditSampled}")} re-decided mutants changed verdict {C(color, "dim", $"on execution order alone — not reproducible; see the note below{flakyNote}")}"
                : $"  {Label(color, "isolation")} {C(color, Green, "audit clean")} {C(color, "dim", $"· {s.AuditSampled} mutants re-decided in a second pass, no verdict changed{flakyNote}")}";
        }
        yield return $"  {Label(color, "workers")}   {s.Workers} warm lanes{(s.Respawns > 0 ? $" · {C(color, Gold, $"{s.Respawns} respawns")}" : "")} · {s.WarmCovered} mutants @ ~{s.MsPerMutant} ms · {s.Cold} cold";
        if (s.DataDenom > 0)
        {
            yield return $"  {Label(color, "data")}      {s.DataKilled}/{s.DataDenom} static-data entries pinned ({100.0 * s.DataKilled / s.DataDenom:F1}%, excluded from score)";
        }
        if (s.HtmlPath is { } hp)
        {
            yield return $"  {Label(color, "report")}    {Esc(color, hp)}{(s.Survived > 0 ? C(color, "dim", $" · {s.Survived} survivors inside") : "")}";
        }
    }

    private static string Label(bool color, string text) => C(color, "dim", text);

    private static (string color, string verdict) ScoreStyle(RunSummary s)
    {
        if (s.Killed + s.Survived == 0)
        {
            return ("dim", "no covered mutants");
        }

        // The same test the exit code applies (exit 2), so the colour and the code agree. An
        // abort exits 130 whatever the partial score, so its line names that code instead.
        if (ExitCodes.IsBelowBreak(s.Killed, s.Survived, s.Score, s.ThresholdBreak))
        {
            return (Red, $"below break ({s.ThresholdBreak}%) · {(s.Aborted ? "partial, exit 130" : "exit 2")}");
        }

        if (s.ThresholdHigh is { } h && s.Score >= h)
        {
            return (Green, $"at/above high ({h}%)");
        }

        if (s.ThresholdBreak is not null || s.ThresholdHigh is not null)
        {
            return (Gold, "between thresholds");
        }

        return s.Score >= 80 ? (Green, "nice and tight")
            : s.Score >= 60 ? (Gold, "room to grow")
                : (Red, "below the bar");
    }

    private static string ScoreText(RunSummary s, bool color)
    {
        var (scol, verdict) = ScoreStyle(s);
        return $"{C(color, $"bold {scol}", $"{s.Score:F1}%")} covered · {C(color, scol, verdict)}{AllMutantsText(s, color)}";
    }

    /// <summary>The score with NoCoverage counted as survived, as Stryker's headline counts it
    /// (#575). The verdict and the break gate stay on the covered score; this only stops a run
    /// where a quarter of the mutants have no test from reading as "nice and tight" alone.
    /// Silent when nothing is uncovered (the two are equal) or nothing is covered (the verdict
    /// already says so).</summary>
    private static string AllMutantsText(RunSummary s, bool color)
    {
        int all = s.Killed + s.Survived + s.NoCoverage;
        return s.NoCoverage == 0 || s.Killed + s.Survived == 0
            ? ""
            : C(color, "dim", $" · {100.0 * s.Killed / all:F1}% of all mutants ({s.NoCoverage:N0} no-cover)");
    }

    private static string TimeoutNote(RunSummary s) =>
        s.TimeoutCoop + s.TimeoutHard > 0 ? $" ({s.TimeoutCoop + s.TimeoutHard} by timeout)" : "";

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
