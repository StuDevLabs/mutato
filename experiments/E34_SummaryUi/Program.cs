// E34 preview harness: renders the REAL SummaryRenderer (src/Mutato.Cli/
// RunSummary.cs) with sample data, so summary tweaks can be eyeballed without
// a full mutation run. Verdict history: round 1 picked the ledger skeleton,
// round 2 picked variant B3 ("bars") — now the one shipped renderer.
//
//   dotnet run --project experiments/E34_SummaryUi          # color, both datasets
//   dotnet run --project experiments/E34_SummaryUi -- plain # plain-mode rendering
using System.Text;
using Mutato.Cli;
using XenoAtom.Ansi;

Console.OutputEncoding = Encoding.UTF8;
bool color = !args.Contains("plain", StringComparer.OrdinalIgnoreCase);

var rough = new RunSummary(
    Scored: 826, Killed: 332, TimeoutCoop: 0, TimeoutHard: 146, Survived: 277, NoCoverage: 217,
    Score: 54.5, ThresholdBreak: null, ThresholdHigh: null,
    Workers: 11, Respawns: 146, WarmCovered: 590, MsPerMutant: 430, Cold: 19,
    BuildS: 6.0, CoverageS: 1.2, WarmS: 57.0, ColdS: 0.0, TotalS: 64.3,
    HardUnguarded: 146, HardGuarded: 0,
    DataKilled: 0, DataDenom: 0,
    HtmlPath: "mutation-report.html");

var clean = new RunSummary(
    Scored: 1786, Killed: 1245, TimeoutCoop: 12, TimeoutHard: 3, Survived: 98, NoCoverage: 443,
    Score: 92.7, ThresholdBreak: 50, ThresholdHigh: 80,
    Workers: 11, Respawns: 0, WarmCovered: 1320, MsPerMutant: 12, Cold: 23,
    BuildS: 8.2, CoverageS: 3.1, WarmS: 21.4, ColdS: 1.9, TotalS: 33.6,
    HardUnguarded: 0, HardGuarded: 3,
    DataKilled: 27, DataDenom: 29,
    HtmlPath: "mutation-report.html");

foreach (var (caption, data) in new[] { ("rough run — 54.5%, hang-heavy, no thresholds configured", rough),
                                        ("clean run — 92.7%, fast suite, thresholds 50/80", clean) })
{
    W(color ? $"[bold]══ {caption} ══[/]" : $"== {caption} ==");
    foreach (var line in SummaryRenderer.Render(data, color))
    {
        W(line);
    }
    W("");
}
return;

void W(string markup) =>
    Console.WriteLine(color ? AnsiMarkup.Render(markup, AnsiCapabilities.Default, 256) : markup);
