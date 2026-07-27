using System.Collections.Concurrent;
using Mutato;
using XenoAtom.Ansi;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Commands;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Input;
using XenoAtom.Terminal.UI.Styling;

namespace Mutato.Cli;

/// <summary>
/// Inline live dashboard (XenoAtom.Terminal.UI, chosen in E31): a `Terminal.Live`
/// region — no alternate screen, scrollback preserved — whose visuals bind to
/// State&lt;T&gt; cells. Orchestrator threads enqueue small update actions; the live
/// loop drains them each frame, so all State mutation happens on the UI loop.
/// On completion the final frame is kept in scrollback and the report tail is
/// appended below with colorized markup.
/// </summary>
public sealed class LiveRunUi : RunUi
{
    private const int BarWidth = 56;

    private readonly ConcurrentQueue<Action> _pending = new();
    private readonly State<string?> _baseline = new("[dim]· baseline[/]");
    private readonly State<string?> _note = new("");
    private readonly State<string?> _sweep = new("[dim]· mutation sweep[/]");
    private readonly State<string?> _tally = new("");
    private readonly State<double> _progress = new(0);
    private readonly State<double> _killed = new(0);
    private readonly State<double> _timeout = new(0);
    private readonly State<double> _survived = new(0);
    private readonly State<double> _noCoverage = new(0);

    private State<string?>[] _lanes = [];
    private Task? _liveTask;
    private volatile bool _stopRequested;
    private volatile bool _liveFailed;

    private int _sweepTotal, _finished;
    private int _killedCount, _timeoutCount, _survivedCount, _respawnCount;
    private int _coldTotal, _coldRunning, _coldDone;
    private System.Diagnostics.Stopwatch? _baselineSw, _sweepSw;

    public override void CatalogReady(string target, int total, int sourceMapped, string scope, int warm, int cold, int workers)
    {
        var header = new Markup(
            $"[bold cyan]dotnet-mutato[/] [dim]·[/] {AnsiMarkup.Escape(target)} " +
            $"[dim]({total} mutants, {sourceMapped} source-mapped, scope {AnsiMarkup.Escape(scope)}, {workers} workers)[/]");

        _lanes = new State<string?>[workers + 1];
        for (int w = 0; w <= workers; w++)
        {
            _lanes[w] = new State<string?>($"[dim]{LaneLabel(w),-5} idle[/]");
        }

        var lanes = new VStack();
        for (int w = 1; w <= workers; w++)
        {
            lanes.Children.Add(new Markup(_lanes[w]));
        }
        if (cold > 0)
        {
            lanes.Children.Add(new Markup(_lanes[0]));
        }

        var chart = new BreakdownChart { ShowValues = true, ShowPercentages = false };
        // Draw the segments flush against each other — the default BreakdownStyle
        // inserts a background-colored gap cell between each, which reads as a
        // distracting notch in a semantic killed/timeout/survived bar.
        chart.SetStyle(BreakdownStyle.Default with { SegmentGap = 0 });
        chart.Segments.Add(new BreakdownSegment().Label(new Markup("[green]killed[/]")).Color(Colors.Green).Value(_killed));
        chart.Segments.Add(new BreakdownSegment().Label(new Markup("[yellow]timeout[/]")).Color(Colors.Gold).Value(_timeout));
        chart.Segments.Add(new BreakdownSegment().Label(new Markup("[red]survived[/]")).Color(Colors.Red).Value(_survived));
        chart.Segments.Add(new BreakdownSegment().Label(new Markup("[dim]no-cover[/]")).Color(Colors.DimGray).Value(_noCoverage));

        var view = new VStack(
            header,
            new Markup(_baseline),
            new Markup(_note),
            new Markup(_sweep),
            new ProgressBar(_progress).MinWidth(BarWidth).MaxWidth(BarWidth),
            new Markup(_tally),
            new TextBlock(""),
            lanes,
            new TextBlock(""),
            chart.MaxWidth(BarWidth));

        _liveTask = Task.Run(() =>
        {
            try
            {
                bool abortHooked = false;
                Terminal.Live(
                    view,
                    ctx =>
                    {
                        // The live host runs the terminal raw (ISIG off), so Ctrl-C arrives
                        // as key input, not a SIGINT — without this command the run cannot
                        // be cancelled at all. A GLOBAL command (not a KeyDown handler):
                        // key events only route to a focused visual and this dashboard
                        // focuses nothing, while global command gestures match with
                        // FocusedElement ?? Root. (Console.CancelKeyPress covers the
                        // plain-mode / signal-delivered path.)
                        if (!abortHooked)
                        {
                            abortHooked = true;
                            ctx.App.AddGlobalCommand(new Command
                            {
                                Id = "mutato.abort",
                                LabelMarkup = "Abort",
                                DescriptionMarkup = "Abort the mutation run and report partial results.",
                                Gesture = new KeyGesture('\u0003', TerminalModifiers.Ctrl),
                                Execute = _ => AbortRequested?.Invoke(),
                            });
                        }
                        while (_pending.TryDequeue(out var apply))
                        {
                            apply();
                        }
                        return _stopRequested ? TerminalLoopResult.StopAndKeepVisual : TerminalLoopResult.Continue;
                    },
                    new TerminalLiveOptions { UpdateWaitDuration = TimeSpan.FromMilliseconds(33) });
            }
            catch
            {
                // Terminal refused live rendering (odd PTY, size probe failure, …):
                // keep running headless — events still drain via StopAsync's fallback
                // and the report tail degrades to plain lines.
                _liveFailed = true;
            }
        });
    }

    public override void BaselineStarted()
    {
        _baselineSw = System.Diagnostics.Stopwatch.StartNew();
        Post(() => _baseline.Value = "[yellow]…[/] baseline [dim](running the suite once, building the coverage map)[/]");
    }

    public override void BaselineProgress(int done, int total) =>
        Post(() => _baseline.Value =
            $"[yellow]…[/] baseline [dim]{done}{(total > 0 ? $"/{total}" : "")} tests  ({_baselineSw?.Elapsed.TotalSeconds ?? 0:F0}s)[/]");

    public override void BaselineResult(bool green, string passed, string failed) =>
        Post(() => _baseline.Value = green
            ? $"[green]✓[/] baseline green [dim]({passed} tests)[/]"
            : $"[red]![/] baseline NOT green: {passed} passed, [red]{failed} failed[/]");

    public override void Note(string line) =>
        Post(() => _note.Value = $"[dim]{AnsiMarkup.Escape(line.Trim())}[/]");

    public override void SweepStarted(int warmCovered, int noCoverage, int coldCount)
    {
        _sweepSw = System.Diagnostics.Stopwatch.StartNew();
        Post(() =>
        {
            _sweepTotal = warmCovered + coldCount;
            _coldTotal = coldCount;
            _noCoverage.Value = noCoverage;
            _sweep.Value = $"[bold]mutation sweep[/] [dim]{warmCovered} warm + {coldCount} cold mutants[/]";
            UpdateTally();
        });
    }

    public override void WarmStarted(int lane, Mutant m) =>
        Post(() => _lanes[lane].Value = $"[dim]{LaneLabel(lane),-5}[/] #{m.Id,-4} {AnsiMarkup.Escape(Location(m))} [dim]{AnsiMarkup.Escape(m.Operator)}[/]");

    public override void WarmFinished(int lane, Mutant m, bool coopTimeout, bool hardKill) =>
        Post(() =>
        {
            CountOutcome(m, coopTimeout || hardKill);
            _lanes[lane].Value = $"[dim]{LaneLabel(lane),-5} idle[/]";
            UpdateTally();
        });

    public override void Respawn(int lane) =>
        Post(() =>
        {
            _respawnCount++;
            _lanes[lane].Value = $"[dim]{LaneLabel(lane),-5}[/] [yellow]respawning worker…[/]";
        });

    public override void ColdStarted(Mutant m) =>
        Post(() => { _coldRunning++; UpdateColdLane(); });

    public override void ColdFinished(Mutant m) =>
        Post(() =>
        {
            _coldRunning--;
            _coldDone++;
            CountOutcome(m, timeout: false);
            UpdateColdLane();
            UpdateTally();
        });

    public override void WarmPhaseDone()
    {
    }

    public override async Task SweepDone()
    {
        Post(() => _sweep.Value = $"[green]✓[/] [bold]mutation sweep[/] [dim]{_finished} mutants ({_sweepSw?.Elapsed.TotalSeconds ?? 0:F1}s)[/]");
        await StopAsync();
    }

    public override void Summary(RunSummary summary)
    {
        // Lines arrive pre-marked-up from the renderer; plain when live failed.
        foreach (var line in SummaryRenderer.Render(summary, color: !_liveFailed))
        {
            if (_liveFailed)
            {
                Console.WriteLine(line);
            }
            else
            {
                Terminal.WriteMarkupLine(line);
            }
        }
    }

    public override void Report(string text)
    {
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (_liveFailed)
            {
                Console.WriteLine(line);
            }
            else
            {
                Terminal.WriteMarkupLine(Colorize(line));
            }
        }
    }

    public override async Task StopAsync()
    {
        _stopRequested = true;
        if (_liveTask is { } t)
        {
            try { await t; } catch { }
        }
        _liveTask = null;
    }

    private void Post(Action apply)
    {
        _pending.Enqueue(apply);
        if (_liveFailed)
        {
            // No live loop draining — apply directly so counters stay truthful.
            while (_pending.TryDequeue(out var a))
            {
                a();
            }
        }
    }

    private void CountOutcome(Mutant m, bool timeout)
    {
        _finished++;
        if (_sweepTotal > 0)
        {
            // ProgressBar.Value is a [0..1] fraction, not a percentage. Feeding it 0-100 pegged the
            // bar full from the first finished mutant, which is what it did until this was noticed
            // while adding the build-phase bar (BuildProgress).
            _progress.Value = (double)_finished / _sweepTotal;
        }

        if (timeout)
        {
            _timeout.Value = ++_timeoutCount;
        }
        else if (m.Status == MutantStatus.Killed)
        {
            _killed.Value = ++_killedCount;
        }
        else if (m.Status == MutantStatus.Survived)
        {
            _survived.Value = ++_survivedCount;
        }
    }

    private void UpdateColdLane() =>
        _lanes[0].Value = $"[dim]cold [/] {_coldDone}/{_coldTotal} done" +
            (_coldRunning > 0 ? $" [dim]· {_coldRunning} running[/]" : "");

    private void UpdateTally() =>
        _tally.Value =
            $"[dim]{_finished}/{_sweepTotal}[/]  " +
            $"[green]✓ {_killedCount} killed[/]  " +
            $"[yellow]⏱ {_timeoutCount} timeout[/]  " +
            $"[red]✗ {_survivedCount} survived[/]" +
            (_respawnCount > 0 ? $"  [yellow]{_respawnCount} respawn[/]" : "");

    private static string LaneLabel(int lane) => lane == 0 ? "cold" : $"w{lane}";

    private static string Location(Mutant m) => m.Source?.Where ?? m.Location;

    /// <summary>Light styling for the plain report tail: diff lines, file rules, score.</summary>
    private static string Colorize(string line)
    {
        var esc = AnsiMarkup.Escape(line);
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith("- "))
        {
            return $"[red]{esc}[/]";
        }

        if (trimmed.StartsWith("+ "))
        {
            return $"[green]{esc}[/]";
        }

        if (trimmed.StartsWith("╶─"))
        {
            return $"[yellow]{esc}[/]";
        }

        if (trimmed.StartsWith("score"))
        {
            return $"[bold]{esc}[/]";
        }

        if (line.Contains("surviving mutants"))
        {
            return $"[red bold]{esc}[/]";
        }

        if (line.Contains("[SURVIVED]"))
        {
            return esc.Replace("[[SURVIVED]]", "[red bold][[SURVIVED]][/]");
        }

        return esc;
    }
}
