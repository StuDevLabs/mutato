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
/// <para>
/// The region <b>reveals progressively</b> rather than drawing the finished layout at zero.
/// An inline region reserves its height by scrolling, so every row it shows before it has
/// anything to say is a row of the user's scrollback spent on nothing — and the sweep
/// scaffolding (N idle worker lanes, an empty bar, an all-zero breakdown chart) is a
/// particularly bad bargain during the baseline, which runs on its own single coverage
/// worker and touches no lane at all. So the baseline phase is two rows (header + a build-
/// style spinner/bar/counter line) and the sweep half appears, via IsVisible, only when
/// <see cref="SweepStarted"/> fires.
/// </para>
/// </summary>
public sealed class LiveRunUi : RunUi
{
    private const int BarWidth = 56;
    // Matches BuildProgress's bar: the baseline row is deliberately the same shape as the
    // build row it replaces, so a run reads as one widget advancing through phases.
    private const int BaselineBarWidth = 24;

    private readonly ConcurrentQueue<Action> _pending = new();
    private readonly State<string?> _baseline = new("");
    private readonly State<string?> _baselineCounts = new("");
    private readonly State<string?> _baselineElapsed = new("");
    private readonly State<string?> _baselineDetail = new("");
    private readonly State<bool> _baselineRunning = new(true);
    private readonly State<bool> _baselineBarVisible = new(false);
    private readonly State<double> _baselineProgress = new(0);
    private readonly State<string?> _note = new("");
    private readonly State<bool> _noteVisible = new(false);
    private readonly State<bool> _sweeping = new(false);
    private readonly State<string?> _sweep = new("");
    private readonly State<string?> _sweepElapsed = new("");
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
    private int _coldTotal, _coldDone, _coldHardKillMs;
    /// <summary>In-flight cold one-shots (mutant id → where it is and when it started). Only ever
    /// touched from the live loop — every mutation arrives through <see cref="Post"/>.</summary>
    private readonly Dictionary<int, (string Where, long StartTick)> _coldInFlight = new();
    private System.Diagnostics.Stopwatch? _baselineSw, _sweepSw;
    private SweepEta? _eta;

    public override void CatalogReady(
        string target,
        int total,
        int sourceMapped,
        string scope,
        int warm,
        int cold,
        int workers)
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

        // The baseline is one long wait with a known end (the host reports its case count in the
        // READY handshake), so it gets the same spinner + bar + counter + clock the build phase
        // does rather than a text line that only moves when a throttled heartbeat lands. Hosts
        // that cannot count up front (MTP reports 0) hide the bar and keep the raw count.
        var baselineBar = new ProgressBar(_baselineProgress).MinWidth(BaselineBarWidth).MaxWidth(BaselineBarWidth);
        baselineBar.SetStyle(ProgressBarStyle.Bracketed);
        baselineBar.BindIsVisible(_baselineBarVisible);
        var baselineRow = new HStack(
            new Spinner().Tone(ControlTone.Primary),
            new Markup("[yellow]baseline[/]"),
            baselineBar,
            new Markup(_baselineCounts),
            new Markup(_baselineElapsed),
            new Markup(_baselineDetail))
        {
            Spacing = 1,
        };
        // Running row and result line are siblings, exactly one visible, rather than one row that
        // reshapes: hiding the spinner would slide the label a column left at the very moment the
        // eye is on it. The spinner and the ✓/! it becomes share column 0, so the swap is a glyph
        // changing, not a line moving.
        baselineRow.BindIsVisible(_baselineRunning);
        var baselineDone = new Markup(_baseline).IsVisible(() => !_baselineRunning.Value);

        var chart = new BreakdownChart { ShowValues = true, ShowPercentages = false };
        // Draw the segments flush against each other — the default BreakdownStyle
        // inserts a background-colored gap cell between each, which reads as a
        // distracting notch in a semantic killed/timeout/survived bar.
        chart.SetStyle(BreakdownStyle.Default with { SegmentGap = 0 });
        chart.Segments.Add(
            new BreakdownSegment().Label(new Markup("[green]killed[/]")).Color(Colors.Green).Value(_killed));
        chart.Segments.Add(
            new BreakdownSegment().Label(new Markup("[yellow]timeout[/]")).Color(Colors.Gold).Value(_timeout));
        chart.Segments.Add(
            new BreakdownSegment().Label(new Markup("[red]survived[/]")).Color(Colors.Red).Value(_survived));
        chart.Segments.Add(
            new BreakdownSegment().Label(new Markup("[dim]no-cover[/]")).Color(Colors.DimGray).Value(_noCoverage));

        // Everything below the note is the sweep's half of the dashboard and stays out of layout
        // (IsVisible == false costs zero rows) until there is a sweep — including the blank
        // spacers, which are structure, not content, and would otherwise be two reserved rows of
        // scrollback showing nothing.
        var sweepHalf = new VStack(
            new HStack(new Markup(_sweep), new Markup(_sweepElapsed)) { Spacing = 1 },
            new ProgressBar(_progress).MinWidth(BarWidth).MaxWidth(BarWidth),
            new Markup(_tally),
            new TextBlock(""),
            lanes,
            new TextBlock(""),
            chart.MaxWidth(BarWidth));
        sweepHalf.BindIsVisible(_sweeping);

        var view = new VStack(
            header,
            baselineRow,
            baselineDone,
            new Markup(_note).IsVisible(_noteVisible),
            sweepHalf)
        {
            // An inline region is as tall as its content, never as tall as the window
            // (see the note in BuildProgress: Align.Stretch is the default and claims it all).
            VerticalAlignment = Align.Start,
        };

        _liveTask = Task.Run(() =>
        {
            // The live host re-parks the cursor on the region's first cell every frame — a
            // block over the header's first character. Hidden for exactly the region's
            // lifetime: the `using` restores it when the loop stops (StopAsync joins this
            // task on every exit path, normal, aborted or failing), so the report tail
            // below the kept frame prints with the cursor back.
            using var cursor = CursorGuard.Hide();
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
                        // The baseline clock ticks off the frame, not off the worker's throttled
                        // PRG heartbeats: a suite that stalls should show a clock that keeps
                        // running and a bar that stops, not a line that freezes whole.
                        if (_baselineSw is { IsRunning: true } bsw)
                        {
                            _baselineElapsed.Value = $"[dim]{bsw.Elapsed.TotalSeconds,5:F1}s[/]";
                        }
                        // Same reasoning for the sweep, and it matters most at the very end: the cold
                        // tail can hold a run open for a minute with the mutant counter frozen at
                        // "379/381" and every lane idle. Ticking the clock and re-rendering the cold
                        // lane off the FRAME is what separates "waiting on a known deadline" from
                        // "hung" — a Polly run sat at exactly that for two minutes and was reported
                        // as a hang.
                        if (_sweepSw is { IsRunning: true } ssw)
                        {
                            var left = _eta?.Remaining(ssw.Elapsed.TotalMilliseconds) is { } l
                                ? $" · {SweepEta.Format(l)} left"
                                : "";
                            _sweepElapsed.Value = $"[dim]{ssw.Elapsed.TotalSeconds,5:F1}s{left}[/]";
                            if (_coldInFlight.Count > 0)
                            {
                                UpdateColdLane();
                            }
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
        Post(() => _baselineDetail.Value = "[dim]running the suite once, building the coverage map[/]");
    }

    public override void BaselineProgress(int done, int total) =>
        Post(() =>
        {
            if (total > 0)
            {
                _baselineBarVisible.Value = true;
                // ProgressBar.Value is a [0..1] fraction, not a percentage. Min() because PRG
                // counts completed CASES against READY's case total and a theory can report more
                // results than cases (see XunitV3Worker) — the bar must not overshoot.
                _baselineProgress.Value = Math.Min(1.0, (double)done / total);
            }

            _baselineCounts.Value = total > 0 ? $"[dim]{done,5}/{total,-5}[/]" : $"[dim]{done,5} tests[/]";
        });

    public override void BaselineResult(bool green, int passed, int failed, int cases)
    {
        _baselineSw?.Stop();
        Post(() =>
        {
            _baselineRunning.Value = false;
            _baseline.Value = green
                ? $"[green]✓[/] baseline green [dim]({BaselineCount(passed, cases)}, {_baselineSw?.Elapsed.TotalSeconds ?? 0:F1}s)[/]"
                : passed == 0 && failed == 0
                    ? "[red]![/] baseline ran [red]NO tests[/]"
                    : $"[red]![/] baseline NOT green: {passed} passed, [red]{failed} failed[/]";
        });
    }

    public override void Note(string line) =>
        Post(() =>
        {
            _note.Value = $"[dim]{AnsiMarkup.Escape(line.Trim())}[/]";
            _noteVisible.Value = true;
        });

    public override void SweepStarted(int warmCovered, int noCoverage, int coldCount, int coldHardKillMs, SweepEta eta)
    {
        _eta = eta;
        _sweepSw = System.Diagnostics.Stopwatch.StartNew();
        Post(() =>
        {
            _sweepTotal = warmCovered + coldCount;
            _coldTotal = coldCount;
            _coldHardKillMs = coldHardKillMs;
            _noCoverage.Value = noCoverage;
            _sweep.Value = $"[bold]mutation sweep[/] [dim]{warmCovered} warm + {coldCount} cold mutants[/]";
            _sweeping.Value = true;
            UpdateTally();
        });
    }

    // A sweep that grows past the lanes it started with (LaneSizing) has no row for the new ones: they
    // still count in the tally, which is what the progress bar shows.
    private void SetLane(int lane, string value)
    {
        if (lane < _lanes.Length)
        {
            _lanes[lane].Value = value;
        }
    }

    public override void WarmStarted(int lane, Mutant m) =>
        Post(
            () => SetLane(
                lane,
                $"[dim]{LaneLabel(lane),-5}[/] #{m.Id,-4} {AnsiMarkup.Escape(Location(m))} [dim]{AnsiMarkup.Escape(m.Operator)}[/]"));

    public override void WarmFinished(int lane, Mutant m, MutantStatus status, bool coopTimeout, bool hardKill)
    {
        _eta?.WarmFinished(m.Id);
        Post(() =>
        {
            CountOutcome(status, coopTimeout || hardKill);
            SetLane(lane, $"[dim]{LaneLabel(lane),-5} idle[/]");
            UpdateTally();
        });
    }

    // The inverse of CountOutcome for a withdrawn timeout: the mutant is going back in the
    // queue, so the progress bar and the timeout tally must give it back.
    public override void WarmRequeued(int lane, Mutant m)
    {
        _eta?.WarmRequeued(m.Id);
        Post(() =>
        {
            _finished--;
            if (_sweepTotal > 0)
            {
                _progress.Value = (double)_finished / _sweepTotal;
            }

            _timeout.Value = --_timeoutCount;
            UpdateTally();
        });
    }

    public override void Respawn(int lane) =>
        Post(() =>
        {
            _respawnCount++;
            SetLane(lane, $"[dim]{LaneLabel(lane),-5}[/] [yellow]respawning worker…[/]");
        });

    public override void ColdQueued(Mutant m)
    {
        _eta?.ColdQueued();
        Post(() =>
        {
            _sweepTotal++;
            _coldTotal++;
            UpdateColdLane();
            UpdateTally();
        });
    }

    public override void ColdStarted(Mutant m)
    {
        _eta?.ColdStarted(m.Id, _sweepSw?.Elapsed.TotalMilliseconds ?? 0);
        Post(() =>
        {
            _coldInFlight[m.Id] = (Location(m), Environment.TickCount64);
            UpdateColdLane();
        });
    }

    public override void ColdFinished(Mutant m, MutantStatus status)
    {
        _eta?.ColdFinished(m.Id, _sweepSw?.Elapsed.TotalMilliseconds ?? 0);
        Post(() =>
        {
            _coldInFlight.Remove(m.Id);
            _coldDone++;
            CountOutcome(status, timeout: false);
            UpdateColdLane();
            UpdateTally();
        });
    }

    public override void WarmPhaseDone() => _eta?.WarmPhaseDone(_sweepSw?.Elapsed.TotalMilliseconds ?? 0);

    public override async Task SweepDone()
    {
        _sweepSw?.Stop();
        Post(() =>
        {
            _sweep.Value = $"[green]✓[/] [bold]mutation sweep[/] [dim]{_finished} mutants ({_sweepSw?.Elapsed.TotalSeconds ?? 0:F1}s)[/]";
            _sweepElapsed.Value = ""; // the total moved into the header; don't print it twice
        });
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
            try
            {
                await t;
            }
            catch { }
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

    private void CountOutcome(MutantStatus status, bool timeout)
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
        else if (status == MutantStatus.Killed)
        {
            _killed.Value = ++_killedCount;
        }
        else if (status == MutantStatus.Survived)
        {
            _survived.Value = ++_survivedCount;
        }
    }

    /// <summary>The cold lane. Unlike a warm lane it can hold one mutant for the better part of a
    /// minute, so it shows WHICH mutant and how long it has left before the hard kill — the oldest
    /// in flight, since that is the one the run is actually waiting on. Amber past three quarters of
    /// the budget: by then it is very likely going to time out, and saying so early is the difference
    /// between a user waiting and a user reaching for Ctrl-C.</summary>
    private void UpdateColdLane()
    {
        var lane = $"[dim]cold [/] {_coldDone}/{_coldTotal} done";
        if (_coldInFlight.Count > 0)
        {
            var oldest = _coldInFlight.OrderBy(kv => kv.Value.StartTick).First();
            var elapsedMs = Environment.TickCount64 - oldest.Value.StartTick;
            var tone = _coldHardKillMs > 0 && elapsedMs > _coldHardKillMs * 3 / 4 ? "yellow" : "dim";
            lane += $" [dim]·[/] #{oldest.Key,-4} {AnsiMarkup.Escape(oldest.Value.Where)}" +
                $" [{tone}]{elapsedMs / 1000}s/{_coldHardKillMs / 1000}s[/]" +
                (_coldInFlight.Count > 1 ? $" [dim](+{_coldInFlight.Count - 1} more)[/]" : "");
        }

        _lanes[0].Value = lane;
    }

    private void UpdateTally() =>
        _tally.Value =
            $"[dim]{_finished}/{_sweepTotal}[/]  " +
            $"[green]✓ {_killedCount} killed[/]  " +
            $"[yellow]⏱ {_timeoutCount} timeout[/]  " +
            $"[red]✗ {_survivedCount} survived[/]" +
            (_respawnCount > 0 ? $"  [yellow]{_respawnCount} respawn[/]" : "");

    private static string LaneLabel(int lane) => lane == 0 ? "cold" : $"w{lane}";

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
