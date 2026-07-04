// E31 XenoAtom.Terminal.UI demo: inline live mutation dashboard.
//
// Interactive TTY: Terminal.Live(visual, onUpdate) renders the dashboard as an
// inline live region (no alternate screen, scrollback preserved). The simulator
// stream is pumped into a queue on a background task; onUpdate (called on the
// UI loop) drains it into State<T> cells, which invalidate the bound visuals.
// When RunCompleted arrives we return TerminalLoopResult.StopAndKeepVisual so
// the final dashboard stays in the scrollback, then append the summary and
// surviving-mutant diffs with plain Terminal.WriteMarkupLine calls.
//
// Non-TTY (piped/CI): the live loop needs a real terminal, so we feature-detect
// via Terminal.IsInteractive / Console.IsOutputRedirected and fall back to a
// plain event log with the same summary, so `dotnet run | tail` works.
using System.Collections.Concurrent;
using E31.Shared;
using XenoAtom.Ansi;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Rendering;
using XenoAtomDemo;

var run = SimRun.Create(SimRun.ScaleFromArgs(args));
var dash = new Dashboard(run);
RunSummary? summary = null;

bool interactive = Terminal.IsInteractive && !Console.IsOutputRedirected;

if (interactive)
{
    var events = new ConcurrentQueue<SimEvent>();
    var pump = Task.Run(async () =>
    {
        await foreach (var evt in run.RunAsync())
        {
            events.Enqueue(evt);
        }
    });

    Terminal.Live(
        dash.View,
        () =>
        {
            while (events.TryDequeue(out var evt))
            {
                dash.Apply(evt);
                if (evt is RunCompleted rc)
                {
                    summary = rc.Summary;
                }
            }
            return summary is not null ? TerminalLoopResult.StopAndKeepVisual : TerminalLoopResult.Continue;
        },
        new TerminalLiveOptions { UpdateWaitDuration = TimeSpan.FromMilliseconds(33) });

    await pump;
}
else
{
    await foreach (var evt in run.RunAsync())
    {
        dash.Apply(evt);
        if (evt is RunCompleted rc)
        {
            summary = rc.Summary;
        }
        else if (Dashboard.PlainLine(evt) is { } line)
        {
            Console.WriteLine(line);
        }
    }
}

PrintSummary(run, summary!);
CaptureSvg(dash.View);
return;

static void PrintSummary(SimRun run, RunSummary s)
{
    string scoreColor = s.Score >= 80 ? "green" : s.Score >= 60 ? "yellow" : "red";
    W("");
    W($"[bold]mutation score[/] [{scoreColor} bold]{s.Score:0.0}%[/] [dim]({s.KilledAll}/{s.KilledAll + s.Survived} killed · wall {s.Wall.TotalSeconds:0.0}s)[/]");
    W($"  [green]{s.Killed} killed[/] [dim]·[/] [yellow]{s.TimeoutCoop} timeout (coop)[/] [dim]·[/] [yellow]{s.TimeoutHard} timeout (hard)[/] [dim]·[/] [red]{s.Survived} survived[/] [dim]·[/] [dim]{s.NoCoverage} no coverage[/]");
    W("");
    W($"[red bold]surviving mutants[/] [dim]({s.Survived})[/]");
    foreach (var m in run.Catalog.Where(m => m.Outcome == MutantOutcome.Survived))
    {
        W($"  [bold]#{m.Id}[/] {m.File}:{m.Line}:{m.Column} [dim]{m.Operator}[/]");
        W($"    [dim]- {AnsiMarkup.Escape(m.Original)}[/]");
        W($"    [red]+ {AnsiMarkup.Escape(m.Mutated)}[/]");
    }
    W("");

    static void W(string markup) => Terminal.WriteMarkupLine(markup);
}

// Offscreen snapshot of the final visual tree -> capture.svg (works even in
// non-TTY mode because VisualSnapshotRenderer renders to a detached CellBuffer).
static void CaptureSvg(Visual view)
{
    try
    {
        var buffer = VisualSnapshotRenderer.Render(view, width: 100);
        string svg = CellBufferSvgExporter.Export(buffer);
        string path = Path.Combine(AppContext.BaseDirectory, "../../../capture.svg");
        File.WriteAllText(Path.GetFullPath(path), svg);
    }
    catch
    {
        // capture is best-effort; never fail the demo over it
    }
}
