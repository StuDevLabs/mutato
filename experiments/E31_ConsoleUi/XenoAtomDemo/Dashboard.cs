// E31 XenoAtom.Terminal.UI demo: reactive dashboard model.
// All mutable UI text/values live in State<T> cells; the visual tree binds to
// them (State<T> implicitly converts to Binding<T>), so setting .Value from the
// live-loop thread invalidates exactly the visuals that read the state.
using E31.Shared;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;

namespace XenoAtomDemo;

public sealed class Dashboard
{
    private readonly State<string?>[] _setup;
    private readonly State<string?> _sweep = new("");
    private readonly State<double> _progress = new(0);
    private readonly State<string?> _tally = new("");
    private readonly State<string?>[] _lanes;
    private readonly State<double> _killed = new(0);
    private readonly State<double> _timeout = new(0);
    private readonly State<double> _survived = new(0);
    private readonly State<double> _noCoverage = new(0);

    private readonly int _total;
    private int _finished;
    private int _killedCount, _timeoutCount, _survivedCount, _noCoverageCount;

    public Visual View { get; }

    public Dashboard(SimRun run)
    {
        _total = run.Catalog.Count;

        _setup =
        [
            new State<string?>($"[dim]· discover[/]"),
            new State<string?>($"[dim]· build[/]"),
            new State<string?>($"[dim]· coverage[/]"),
        ];

        _lanes = new State<string?>[SimRun.Workers + 1];
        for (int w = 0; w <= SimRun.Workers; w++)
        {
            _lanes[w] = new State<string?>($"[dim]{LaneLabel(w),-5} idle[/]");
        }

        var chart = new BreakdownChart { ShowValues = true, ShowPercentages = false };
        chart.Segments.Add(new BreakdownSegment().Label(new Markup("[green]killed[/]")).Color(Colors.Green).Value(_killed));
        chart.Segments.Add(new BreakdownSegment().Label(new Markup("[yellow]timeout[/]")).Color(Colors.Gold).Value(_timeout));
        chart.Segments.Add(new BreakdownSegment().Label(new Markup("[red]survived[/]")).Color(Colors.Red).Value(_survived));
        chart.Segments.Add(new BreakdownSegment().Label(new Markup("[dim]no-cover[/]")).Color(Colors.DimGray).Value(_noCoverage));

        var lanes = new VStack();
        for (int w = 1; w <= SimRun.Workers; w++)
        {
            lanes.Children.Add(new Markup(_lanes[w]));
        }
        lanes.Children.Add(new Markup(_lanes[0])); // cold lane last

        View = new VStack(
            new Markup($"[bold cyan]dotnet-mutato[/] [dim]·[/] Acme.Resilience [dim]({_total} mutants, {SimRun.TestCount} tests, {SimRun.Workers} workers)[/]"),
            new TextBlock(""),
            new Markup(_setup[0]),
            new Markup(_setup[1]),
            new Markup(_setup[2]),
            new TextBlock(""),
            new Markup(_sweep),
            new ProgressBar(_progress).MinWidth(56).MaxWidth(56),
            new Markup(_tally),
            new TextBlock(""),
            lanes,
            new TextBlock(""),
            chart.MaxWidth(56),
            new TextBlock(""));
    }

    public void Apply(SimEvent evt)
    {
        switch (evt)
        {
            case PhaseStarted(var p, var detail) when p <= SimPhase.Coverage:
                _setup[(int)p].Value = $"[yellow]…[/] [bold]{PhaseName(p),-9}[/][dim]{detail}[/]";
                break;

            case PhaseCompleted(var p, var elapsed, var detail) when p <= SimPhase.Coverage:
                _setup[(int)p].Value = $"[green]✓[/] [bold]{PhaseName(p),-9}[/][dim]{detail}  ({elapsed.TotalSeconds:0.0}s)[/]";
                break;

            case PhaseStarted(SimPhase.Warm, var detail):
                _sweep.Value = $"[bold]mutation sweep[/] [dim]{detail}[/]";
                UpdateTally();
                break;

            case PhaseCompleted(SimPhase.Cold, var elapsed, _):
                _sweep.Value = $"[green]✓[/] [bold]mutation sweep[/] [dim]{_total} mutants ({elapsed.TotalSeconds:0.0}s)[/]";
                break;

            case MutantStarted(var w, var m):
                _lanes[w].Value = $"[dim]{LaneLabel(w),-5}[/] #{m.Id,-3} {m.File}:{m.Line} [dim]{m.Operator}[/]";
                break;

            case MutantFinished(var w, var m):
                Count(m.Outcome);
                _finished++;
                _progress.Value = 100.0 * _finished / _total;
                _lanes[w].Value = $"[dim]{LaneLabel(w),-5} idle[/]";
                UpdateTally();
                break;
        }
    }

    private void Count(MutantOutcome outcome)
    {
        switch (outcome)
        {
            case MutantOutcome.Killed:
                _killed.Value = ++_killedCount;
                break;
            case MutantOutcome.TimeoutCoop:
            case MutantOutcome.TimeoutHard:
                _timeout.Value = ++_timeoutCount;
                break;
            case MutantOutcome.Survived:
                _survived.Value = ++_survivedCount;
                break;
            case MutantOutcome.NoCoverage:
                _noCoverage.Value = ++_noCoverageCount;
                break;
        }
    }

    private void UpdateTally() =>
        _tally.Value =
            $"[dim]{_finished}/{_total}[/]  " +
            $"[green]✓ {_killedCount} killed[/]  " +
            $"[yellow]⏱ {_timeoutCount} timeout[/]  " +
            $"[red]✗ {_survivedCount} survived[/]  " +
            $"[dim]{_noCoverageCount} no-cover[/]";

    private static string PhaseName(SimPhase p) => p.ToString().ToLowerInvariant();

    private static string LaneLabel(int worker) => worker == 0 ? "cold" : $"w{worker}";

    /// <summary>Plain, markup-free log line for non-TTY (CI) mode.</summary>
    public static string? PlainLine(SimEvent evt) => evt switch
    {
        PhaseStarted(var p, var d) => $"[start] {p.ToString().ToLowerInvariant(),-8} {d}",
        PhaseCompleted(var p, var e, var d) => $"[done ] {p.ToString().ToLowerInvariant(),-8} {d} ({e.TotalSeconds:0.0}s)",
        MutantFinished(var w, var m) =>
            $"[{OutcomeTag(m.Outcome)}] #{m.Id,-3} {m.File}:{m.Line} {m.Operator} ({m.ElapsedMs}ms, {(w == 0 ? "cold" : $"w{w}")})",
        _ => null,
    };

    private static string OutcomeTag(MutantOutcome o) => o switch
    {
        MutantOutcome.Killed => "kill ",
        MutantOutcome.TimeoutCoop => "t/out",
        MutantOutcome.TimeoutHard => "T/OUT",
        MutantOutcome.Survived => "SURV ",
        _ => "nocov",
    };
}
