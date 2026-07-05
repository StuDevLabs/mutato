// E31 Spectre.Console demo: "rich console" (inline, scrollback preserved) —
// status spinners for setup phases, multi-task live progress for the mutant
// sweep, then a static summary with breakdown chart and survivor diffs.
using E31.Shared;
using Spectre.Console;

var run = SimRun.Create(SimRun.ScaleFromArgs(args));
var events = run.RunAsync().GetAsyncEnumerator();

async Task<SimEvent?> Next() => await events.MoveNextAsync() ? events.Current : null;

AnsiConsole.Write(new Rule("[bold deepskyblue1]dotnet-mutato[/] [dim]Acme.Resilience[/]") { Justification = Justify.Left });

// ── Setup phases: one Status spinner per phase, ✓ line left in scrollback ──
foreach (var phase in new[] { SimPhase.Discover, SimPhase.Build, SimPhase.Coverage })
{
    string label = phase switch
    {
        SimPhase.Discover => "discovering projects",
        SimPhase.Build => "building + weaving mutants (csc-mutato, single pass)",
        _ => "coverage baseline",
    };
    PhaseCompleted? done = null;
    await AnsiConsole.Status()
        .Spinner(Spinner.Known.Dots)
        .SpinnerStyle(Style.Parse("deepskyblue1"))
        .StartAsync(label + "…", async _ =>
        {
            while (done is null && await Next() is { } evt)
            {
                if (evt is PhaseCompleted pc && pc.Phase == phase)
                {
                    done = pc;
                }
            }
        });
    AnsiConsole.MarkupLine($"[green]✓[/] {label} [dim]({done!.Elapsed.TotalSeconds:0.0}s)[/]  [grey]{done.Detail.EscapeMarkup()}[/]");
}

AnsiConsole.MarkupLine($"[grey]mutants: {run.Catalog.Count} total — {run.Warm.Count} warm, {run.ColdMutants.Count} cold(.cctor), {SimRun.Workers} workers[/]");
AnsiConsole.WriteLine();

// ── Mutant sweep: overall bar + one live row per warm worker + cold lane ──
var survivors = new List<SimMutant>();
RunSummary? summary = null;
int killed = 0, timeouts = 0, noCov = 0;

await AnsiConsole.Progress()
    .Columns(
        new TaskDescriptionColumn { Alignment = Justify.Left },
        new ProgressBarColumn(),
        new PercentageColumn(),
        new RemainingTimeColumn(),
        new SpinnerColumn(Spinner.Known.Dots))
    .StartAsync(async ctx =>
    {
        var overall = ctx.AddTask("[bold]mutants[/]", maxValue: run.Catalog.Count);
        var lanes = new Dictionary<int, ProgressTask>();
        for (int w = 1; w <= SimRun.Workers; w++)
        {
            lanes[w] = ctx.AddTask($"[dim]w{w}[/] idle", maxValue: 1).IsIndeterminate();
        }
        lanes[0] = ctx.AddTask("[dim]cold[/] idle", maxValue: 1).IsIndeterminate();

        while (await Next() is { } evt)
        {
            switch (evt)
            {
                case MutantStarted(var w, var m):
                    string lane = w == 0 ? "cold" : $"w{w}";
                    lanes[w].Description = $"[dim]{lane}[/] [yellow]#{m.Id}[/] {m.File.EscapeMarkup()}:{m.Line} [grey]{m.Operator}[/]";
                    break;

                case MutantFinished(var w, var m):
                    overall.Increment(1);
                    switch (m.Outcome)
                    {
                        case MutantOutcome.Survived: survivors.Add(m); break;
                        case MutantOutcome.NoCoverage: noCov++; break;
                        case MutantOutcome.TimeoutCoop or MutantOutcome.TimeoutHard: timeouts++; killed++; break;
                        default: killed++; break;
                    }
                    string tally = $"[green]{killed} killed[/] · [red]{survivors.Count} survived[/] · [yellow]{timeouts} timeout[/]";
                    overall.Description = $"[bold]mutants[/]  {tally}";
                    lanes[w].Description = $"[dim]{(w == 0 ? "cold" : $"w{w}")} idle[/]";
                    break;

                case RunCompleted rc:
                    summary = rc.Summary;
                    foreach (var t in lanes.Values)
                    {
                        t.StopTask();
                    }
                    break;
            }
        }
        overall.StopTask();
    });

// ── Final report: score panel, outcome breakdown, survivor diffs ──
var s = summary!;
var scoreColor = s.Score >= 80 ? "green" : s.Score >= 60 ? "yellow" : "red";

AnsiConsole.Write(new Panel(new Markup(
        $"[bold {scoreColor}]{s.Score:0.0}%[/] [dim]mutation score (covered)[/]\n" +
        $"killed [green]{s.KilledAll}[/] [dim](incl {s.TimeoutCoop} coop + {s.TimeoutHard} hard-kill timeouts)[/]" +
        $"   survived [red]{s.Survived}[/]   no-coverage [grey]{s.NoCoverage}[/]\n" +
        $"[dim]wall time {s.Wall.TotalSeconds:0.0}s · {SimRun.Workers} workers · threshold at/above high (80%)[/]"))
    { Header = new PanelHeader(" result "), Border = BoxBorder.Rounded, BorderStyle = Style.Parse("grey") });

AnsiConsole.Write(new BreakdownChart()
    .Width(64)
    .AddItem("killed", s.Killed, Color.Green)
    .AddItem("timeout", s.TimeoutCoop + s.TimeoutHard, Color.Yellow)
    .AddItem("survived", s.Survived, Color.Red)
    .AddItem("no cover", s.NoCoverage, Color.Grey));

AnsiConsole.WriteLine();
AnsiConsole.MarkupLine($"[bold red]{survivors.Count} surviving mutants[/] [dim](test gaps)[/]");
foreach (var group in survivors.GroupBy(m => m.File).OrderBy(g => g.Key))
{
    AnsiConsole.Write(new Rule($"[yellow]{group.Key.EscapeMarkup()}[/]") { Justification = Justify.Left, Style = Style.Parse("grey") });
    foreach (var m in group.OrderBy(m => m.Line))
    {
        AnsiConsole.MarkupLine($"  [yellow]#{m.Id}[/] {m.File.EscapeMarkup()}:{m.Line}:{m.Column} [grey]{m.Operator}[/] [red][[SURVIVED]][/]");
        AnsiConsole.MarkupLine($"    [red]- {m.Original.EscapeMarkup()}[/]");
        AnsiConsole.MarkupLine($"    [green]+ {m.Mutated.EscapeMarkup()}[/]");
    }
}
AnsiConsole.WriteLine();
AnsiConsole.MarkupLine("[dim]Stryker JSON: mutation-report.json · HTML report: mutation-report.html[/]");
