using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Mutato.Cli.Model;
using Mutato.Cli.Sweep;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Commands;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Input;
using static Mutato.Cli.Presentation.RunCards;

namespace Mutato.Cli.Presentation;

/// <summary>
/// The interactive run, drawn as cards (parts in <see cref="RunCards"/>):
/// <code>
///   ◆ mutato      what is mutated, against which tests, with which settings    (SetupLog, when the build starts)
///   prepare       build ✓ · host · mutants · coverage pass · recheck, then the notes they produced
///   sweep         progress, outcome tiles and a lane table while it runs; one summary row when it ends
///   results       the score in block digits beside the outcome and phase bars, then the ledger's rows
///   notes         what the sweep and the report tail had to say
/// </code>
/// Two inline live regions (XenoAtom <c>Terminal.Live</c>: no alternate screen, scrollback kept), one per live
/// card. The prepare card is live from the catalog to the sweep and the sweep card from there to its end; each
/// stops keeping its final frame, so scrollback holds the finished cards and never the scaffolding (the sweep
/// card drops its lane table as it ends). The results and notes cards are written once, statically.
/// <para>
/// Orchestrator threads enqueue small update actions and the live loop drains them each frame, so every
/// <see cref="State{T}"/> write happens on the UI loop. Clocks tick off the frame, not off events, so a stalled
/// suite shows a clock that runs and a count that doesn't, rather than a line that freezes whole.
/// </para>
/// <para>
/// Notes keep the plain prose the engine writes; <see cref="CardNote"/> reads its topic and warning mark back
/// out, so the plain output stays byte-identical.
/// </para>
/// </summary>
internal sealed class LiveRunUi(TimeProvider time) : RunUi
{
    private const int LocationWidth = 30;
    private const int OperatorWidth = 17;

    private readonly ConcurrentQueue<Action> _pending = new();
    /// <summary>Serializes the drains that run off the live loop (no region, or a failed one): cold workers post
    /// from several threads, and the actions write plain fields.</summary>
    private readonly Lock _fallbackGate = new();
    /// <summary>Set once a region has drawn a frame. Until the prepare card has, the setup lines it claimed exist
    /// nowhere else, so a region that fails before its first frame prints them.</summary>
    private volatile bool _framed;
    private IReadOnlyList<string> _claimedPlain = [];
    private Task? _liveTask;
    private volatile bool _stopRequested;
    private volatile bool _liveFailed;
    private volatile bool _regionActive;
    private int _width;
    /// <summary>The coverage and recheck bar: 40 on a wide card, less on a narrow one, so the count and clock
    /// beside it ("12,345/12,345  1m23s") always fit.</summary>
    private int _lineWidth = 40;

    // ---- prepare card ----------------------------------------------------------------------------------------
    private readonly State<string?> _prepClock = new("");
    private readonly State<string?> _coverageRow = new("");
    private readonly State<string?> _recheckGlyph = new("");
    private readonly State<string?> _recheckRow = new("");
    private readonly State<bool> _recheckVisible = new(false);
    private readonly VStack _prepNotes = new();
    private readonly List<CardNote> _prepNoteList = [];
    // Timestamps on the run's clock: when the coverage pass and its recheck started; null before they do.
    private long? _baselineBegan;
    private long? _recheckBegan;
    private double _coverageSeconds;
    private int _baselineDone, _baselineTotal;
    private bool _baselineRunning;
    private bool _recheckAbsorbed;
    private bool _recheckHung;
    /// <summary>The prepare card's rows, and the suite the coverage row is for in a run with several (ADR 0002): each
    /// suite's finished coverage row stays above the next one's.</summary>
    private VStack? _prepRows;
    private string _coverageSuite = "";

    // ---- sweep card ------------------------------------------------------------------------------------------
    private bool _sweepStarted;
    private string _sweepTitle = "sweep";
    private readonly State<string?> _sweepClock = new("");
    private readonly State<string?> _sweepHead = new("");
    private Group? _sweepCard;
    private readonly State<bool> _sweepRunning = new(true);
    private readonly State<bool> _coldVisible = new(false);
    private readonly State<string?>[] _tiles = [new(""), new(""), new(""), new("")];
    private State<string?>[] _laneRows = [];
    private readonly State<string?> _coldRow = new("");
    private (Mutant? M, long StartTick, bool Respawning)[] _lanes = [];
    private int _lanesShown;
    private int _locationWidth = LocationWidth, _operatorWidth = OperatorWidth;
    private long? _sweepBegan;
    private SweepEta? _eta;
    private int _sweepTotal, _finished, _killedCount, _timeoutCount, _survivedCount, _noCoverage;
    private int _warmTotal, _coldTotal, _coldDone, _coldHardKillMs;
    /// <summary>In-flight cold one-shots (mutant id → where it is and when it started). Only ever touched from
    /// the live loop — every mutation arrives through <see cref="Post"/>.</summary>
    private readonly Dictionary<int, (string Where, long StartTick)> _coldInFlight = new();

    // ---- notes after the prepare card, and the report tail -----------------------------------------------------
    private readonly List<CardNote> _runNotes = [];
    private bool _summaryShown;
    private bool _aborting;

    public override void CatalogReady(
        string target,
        int total,
        int sourceMapped,
        string scope,
        int warm,
        int cold,
        int workers)
    {
        _width = Width();
        _lineWidth = Math.Clamp(_width - 4 - (LabelWidth + 2) - 24, 8, 40);
        var (facts, lines, plain) = SetupLog.Claim();
        _claimedPlain = plain;
        foreach (var line in lines)
        {
            AddNote(_prepNoteList, line);
        }

        var rows = new VStack();
        rows.Children.Add(Mk(Step(Done, "build", facts.GetValueOrDefault(SetupFact.Build, Dim("ready")))));
        if (facts.GetValueOrDefault(SetupFact.Precompile) is { } precompiled)
        {
            rows.Children.Add(Mk(Step(Done, "precompile", precompiled)));
        }
        if (facts.GetValueOrDefault(SetupFact.Host) is { } host)
        {
            rows.Children.Add(LabelledRow(Done, "host", host, _width));
        }

        if (facts.GetValueOrDefault(SetupFact.Scope) is { } since)
        {
            rows.Children.Add(LabelledRow(Dim("·"), "scope", since, _width));
        }

        var mapped = sourceMapped < total ? $" · {sourceMapped:N0} source-mapped" : "";
        rows.Children.Add(Mk(Step(Done, "mutants",
            $"[bold]{total:N0}[/] {Dim($"· {warm:N0} warm · {cold:N0} cold (.cctor){mapped}")}")));
        _prepRows = rows;
        rows.Children.Add(new Markup(_coverageRow));
        rows.Children.Add(LabelledRow(_recheckGlyph, "recheck", _recheckRow, _width).IsVisible(_recheckVisible));
        rows.Children.Add(_prepNotes);
        RebuildNotes(_prepNotes, _prepNoteList);
        _coverageRow.Value = Step(Pending, "coverage", Dim("waiting for the coverage worker"));

        _lanes = new (Mutant?, long, bool)[workers + 1];
        var card = Card(rows, Title("prepare"), new Markup(_prepClock), width: _width);
        card.VerticalAlignment = Align.Start;
        StartRegion(card, PrepareFrame);
    }

    private void PrepareFrame()
    {
        _prepClock.Value = $" {Dim(Seconds(SinceStart()))} ";
        if (!_baselineRunning)
        {
            return;
        }

        var elapsed = Since(_recheckBegan ?? _baselineBegan);
        var spin = Fg(Live, SpinnerAt((long)elapsed.TotalMilliseconds).ToString());
        var clock = Dim(Seconds(elapsed.TotalSeconds));
        var progress = _baselineTotal > 0
            ? $"{Line((double)_baselineDone / _baselineTotal, _lineWidth, Cover)}  {_baselineDone:N0}{Dim($"/{_baselineTotal:N0}")}"
            : $"{_baselineDone:N0} {Dim("tests")}";
        if (_recheckBegan is null)
        {
            _coverageRow.Value = Step(spin, "coverage", $"{_coverageSuite}{progress}  {clock}");
        }
        else
        {
            _recheckGlyph.Value = spin;
            _recheckRow.Value = $"{progress}  {clock}";
        }
    }

    /// <summary>Seconds since the process started, so the prepare card's clock carries on from the build's
    /// rather than starting again at zero when the card is redrawn.</summary>
    private double SinceStart()
    {
        try
        {
            return (time.GetLocalNow() - Process.GetCurrentProcess().StartTime).TotalSeconds;
        }
        catch
        {
            return 0;
        }
    }

    public override void BaselineStarted()
    {
        _baselineBegan = time.GetTimestamp();
        Post(() =>
        {
            _baselineRunning = true;
            _coverageRow.Value = Step(
                Fg(Live, "⠋"),
                "coverage",
                _coverageSuite + Dim("running the suite once, building the coverage map"));
        });
    }

    public override void BaselineProgress(int done, int total) =>
        // Min() because PRG counts completed CASES against READY's case total and a theory can report more
        // results than cases (xUnit theories): the line must not overshoot.
        Post(() => (_baselineDone, _baselineTotal) = (total > 0 ? Math.Min(done, total) : done, total));

    public override void RecheckStarted(string line, bool overlapped = false)
    {
        if (overlapped)
        {
            Post(() =>
            {
                _recheckVisible.Value = true;
                _recheckGlyph.Value = Dim("·");
                _recheckRow.Value = Dim("running beside the sweep");
                // A pass forced past --no-recheck says why (a suite quirk); keep that visible.
                if (_liveFailed)
                {
                    Console.WriteLine(line);
                }
                else if (!line.Contains("--no-recheck skips it", StringComparison.Ordinal))
                {
                    AddNote(_prepNoteList, line);
                    RebuildNotes(_prepNotes, _prepNoteList);
                }
            });
            return;
        }

        var coverageS = Since(_baselineBegan).TotalSeconds;
        Post(() =>
        {
            _coverageSeconds = coverageS;
            _coverageRow.Value = Step(
                Done,
                "coverage",
                $"{_coverageSuite}suite ran {Dim($"· coverage mapped · {Seconds(coverageS)}")}");
            _recheckBegan = time.GetTimestamp();
            _baselineDone = 0;
            _recheckVisible.Value = true;
            _recheckGlyph.Value = Fg(Live, "⠋");
            _recheckRow.Value = Dim("running the suite a second time in the same process");
            // A pass forced past --no-recheck says why (a suite quirk); keep that where progress won't overwrite it.
            if (_liveFailed)
            {
                Console.WriteLine(line);
            }
            else if (!line.Contains("--no-recheck skips it", StringComparison.Ordinal))
            {
                AddNote(_prepNoteList, line);
                RebuildNotes(_prepNotes, _prepNoteList);
            }
        });
    }

    public override void BaselineResult(bool green, int passed, int failed, int cases)
    {
        var total = Since(_baselineBegan).TotalSeconds;
        Post(() =>
        {
            _baselineRunning = false;
            var coverageS = _recheckBegan is null ? total : _coverageSeconds;
            var results = cases <= 0 || cases == passed ? "" : $" · {passed:N0} passing results";
            _coverageRow.Value = green
                ? Step(
                    Done,
                    "coverage",
                    $"{_coverageSuite}[bold]{(cases > 0 ? cases : passed):N0} tests[/] green{Dim($"{results} · coverage mapped · {Seconds(coverageS)}")}")
                : passed == 0 && failed == 0
                    ? Step(Failed, "coverage", $"{_coverageSuite}[{Surv}]ran NO tests[/]")
                    : Step(
                        Failed,
                        "coverage",
                        $"{_coverageSuite}NOT green: {passed:N0} passed, [{Surv}]{failed:N0} failed[/]");
            if (_recheckBegan is { } recheckBegan)
            {
                var recheckS = time.GetElapsedTime(recheckBegan).TotalSeconds;
                _recheckGlyph.Value = _recheckHung ? Fg(Gold, "!") : Done;
                _recheckRow.Value = _recheckHung
                    ? $"[{Gold}]no answer[/] {Dim($"· the second pass hung and its worker was killed · {Seconds(recheckS)}")}"
                    : $"second pass finished {Dim($"· {Seconds(recheckS)}")}";
            }
        });
    }

    public override void Note(string line)
    {
        if (_liveFailed)
        {
            Console.WriteLine(line);
            return;
        }

        Post(() =>
        {
            if (!_sweepStarted && _liveFailed)
            {
                // The region failed after the check above: no prepare card will draw this note, so print it.
                Console.WriteLine(line);
                return;
            }

            if (!_sweepStarted)
            {
                // The recheck's verdict reads best on the recheck's own row.
                if (!CardNote.IsContinuation(line) && CardNote.Parse(line) is
                    {
                        Topic: "recheck"
                    } r && !_recheckAbsorbed)
                {
                    _recheckAbsorbed = true;
                    _recheckVisible.Value = true;
                    _recheckGlyph.Value = r.Warn ? Fg(Gold, "!") : _recheckBegan is null ? Dim("·") : Done;
                    _recheckRow.Value = r.Warn ? Esc(r.Text) : Dim(Esc(r.Text));
                    return;
                }

                if (line.Contains("second unmutated pass hung", StringComparison.Ordinal))
                {
                    _recheckHung = true;
                }

                AddNote(_prepNoteList, line);
                RebuildNotes(_prepNotes, _prepNoteList);
                return;
            }

            var note = AddNote(_runNotes, line);
            if (line.Contains("aborting (", StringComparison.Ordinal))
            {
                _aborting = true;
                note = _runNotes[^1] = note with { Topic = "abort", Warn = true };
            }

            if (note.Warn)
            {
                SetFoot(Foot(note, Gold));
            }
        });
    }

    /// <summary>A note's one line in the sweep card's bottom border, cut to fit.</summary>
    private string Foot(CardNote note, string color)
    {
        var named = note.Topic.Length > 0 && !note.Text.StartsWith(note.Topic, StringComparison.OrdinalIgnoreCase);
        var text = (named ? $"{note.Topic}: " : "") + note.Text;
        return $" {Fg(color, Esc(TrimEnd(text, Math.Max(10, _width - 12))))} ";
    }

    /// <summary>The sweep card's bottom border: the latest warning, or nothing. Runs on the live loop.</summary>
    private void SetFoot(string? markup)
    {
        if (_sweepCard is { } card)
        {
            card.BottomLeftText = markup is null ? null : Mk(markup);
        }
    }

    private static string TrimEnd(string plain, int width) => plain.Length <= width
        ? plain
        : plain[..(width - 1)] + "…";

    /// <summary>A suite's coverage pass in a run with several (ADR 0002): the last suite's coverage and recheck rows are
    /// kept as they finished, and the next suite gets rows of its own, named for it. Its notes follow a line naming it.
    /// </summary>
    public override void SuiteCovering(string suite, int index, int count) =>
        Post(() =>
        {
            if (index > 0 && _prepRows is { } rows && rows.Children.Count > 0)
            {
                var at = Math.Max(0, rows.Children.Count - 3);
                rows.Children.Insert(at, Mk(_coverageRow.Value ?? ""));
                if (_recheckVisible.Value)
                {
                    rows.Children.Insert(at + 1,
                        LabelledRow(_recheckGlyph.Value ?? "", "recheck", _recheckRow.Value ?? "", _width));
                }
            }
            _coverageSuite = $"{Esc(suite)} {Dim("·")} ";
            _recheckBegan = null;
            _recheckAbsorbed = false;
            _recheckHung = false;
            _recheckVisible.Value = false;
            _baselineDone = _baselineTotal = 0;
            _coverageRow.Value = Step(Pending, "coverage", _coverageSuite + Dim("waiting for the coverage worker"));
            AddNote(_prepNoteList, $"  suite     : {index + 1}/{count} {suite}");
            RebuildNotes(_prepNotes, _prepNoteList);
        });

    /// <summary>A suite's sweep in a run with several: its card is titled for it, and counts from zero.</summary>
    public override void SuiteSweeping(string suite, int index, int count) =>
        _sweepTitle = $"sweep · {index + 1}/{count} {suite}";

    public override void SweepStarted(int warmCovered, int noCoverage, int coldCount, int coldHardKillMs, SweepEta eta)
    {
        _eta = eta;
        // The prepare card is finished: keep it in scrollback, and give the sweep its own region.
        StopRegion();
        _sweepStarted = true;
        _sweepBegan = time.GetTimestamp();
        _sweepTotal = warmCovered + coldCount;
        _warmTotal = warmCovered;
        _coldTotal = coldCount;
        _coldHardKillMs = coldHardKillMs;
        _noCoverage = noCoverage;
        // From zero: a run with several suites sweeps each in turn, a card each (ADR 0002).
        _finished = _killedCount = _timeoutCount = _survivedCount = _coldDone = 0;
        _coldInFlight.Clear();
        Array.Fill(_lanes, (null, 0, false));
        _sweepRunning.Value = true;
        _coldVisible.Value = coldCount > 0;
        if (_liveFailed)
        {
            return;
        }

        StartRegion(SweepCard(), SweepFrame);
    }

    private Visual SweepCard()
    {
        int workers = _lanes.Length - 1;
        // Columns from the card: lane, mutant and the clock are fixed, and the location and operator share the
        // rest, so a narrow terminal shortens them before it loses the clock.
        int flexible = _width - 4 - 6 - 8 - 10;
        _operatorWidth = Math.Clamp(flexible / 3, 8, OperatorWidth);
        _locationWidth = Math.Clamp(flexible - _operatorWidth - 2, 12, LocationWidth);
        // A lane per row while there is room; a short terminal folds the rest into one row, since an inline region
        // taller than the window cannot be redrawn in place.
        // Four tiles abreast while each keeps 12 columns (its label and border); two by two on a narrower card,
        // which takes three more rows from the lanes.
        bool abreast = (_width - 4 - 3) / 4 >= 12;
        int room = Math.Max(4, WindowHeight() - (abreast ? 18 : 21));
        _lanesShown = workers <= room ? workers : room - 1;
        _laneRows = Enumerable.Range(0, _lanesShown + 1).Select(_ => new State<string?>("")).ToArray();

        string[] names = ["killed", "survived", "timeout", "no-cover"];
        string[] colors = [Kill, Surv, Gold, NoCov];
        int tileWidth = abreast ? (_width - 4 - 3) / 4 : (_width - 4 - 1) / 2;
        var tileRows = new[] { new HStack { Spacing = 1 }, new HStack { Spacing = 1 } };
        for (int i = 0; i < 4; i++)
        {
            var tile = new Group
            {
                Content = new Markup(_tiles[i]).HorizontalAlignment(Align.Center),
                TopLeftText = Mk($"[{colors[i]}]{names[i]}[/]"),
            };
            tile.SetStyle(XenoAtom.Terminal.UI.Styling.GroupStyle.Rounded with
            {
                BorderCellStyle = Style.None.WithForeground(ColorOf(Chrome)),
            });
            tileRows[abreast || i < 2 ? 0 : 1].Children.Add(tile.MinWidth(tileWidth).MaxWidth(tileWidth));
        }

        Visual tiles = abreast ? tileRows[0] : new VStack(tileRows[0], tileRows[1]);

        var table = new VStack(
            new TextBlock(""),
            Mk(
                Dim(
                    $"{Pad("lane", 6)}{Pad("mutant", 8)}{Pad("location", _locationWidth + 1)}{Pad("operator", _operatorWidth + 1)}time")),
            Mk(Fg(Chrome, new string('─', _width - 4))));
        for (int i = 0; i < _lanesShown; i++)
        {
            table.Children.Add(new Markup(_laneRows[i]));
        }

        if (_lanesShown < workers)
        {
            table.Children.Add(new Markup(_laneRows[_lanesShown]));
        }

        table.Children.Add(new Markup(_coldRow).IsVisible(_coldVisible));
        table.BindIsVisible(_sweepRunning);

        var card = Card(new VStack(new Markup(_sweepHead), new TextBlock(""), tiles, table), Title(_sweepTitle),
            new Markup(_sweepClock), width: _width);
        card.VerticalAlignment = Align.Start;
        _sweepCard = card;
        return card;
    }

    private static int WindowHeight()
    {
        try
        {
            return Console.WindowHeight;
        }
        catch
        {
            return 50;
        }
    }

    private TimeSpan Since(long? began) => began is { } at ? time.GetElapsedTime(at) : TimeSpan.Zero;

    private void SweepFrame()
    {
        if (_sweepBegan is not { } sweepBegan)
        {
            return;
        }

        int[] values = [_killedCount, _survivedCount, _timeoutCount, _noCoverage];
        string[] colors = [Kill, Surv, Gold, NoCov];
        for (int i = 0; i < 4; i++)
        {
            _tiles[i].Value = $"[bold {colors[i]}]{values[i]:N0}[/]";
        }

        if (!_sweepRunning.Value)
        {
            return;
        }

        var elapsedMs = time.GetElapsedTime(sweepBegan).TotalMilliseconds;
        var left = _eta?.Read(elapsedMs) is { } l ? $" · {SweepEta.Describe(l)}" : "";
        _sweepClock.Value = $" {Dim(Seconds(elapsedMs / 1000) + left)} ";
        double f = _sweepTotal > 0 ? (double)_finished / _sweepTotal : 0;
        _sweepHead.Value = $"{Line(f, Math.Max(20, _width - 30))}  [bold]{_finished:N0}[/]{Dim($" / {_sweepTotal:N0}")}  {Dim($"{f * 100:F0}%")}";

        var now = Mutato.Cli.Clock.NowMs(time);
        for (int lane = 1; lane <= _lanesShown; lane++)
        {
            _laneRows[lane - 1].Value = LaneRow(lane, now);
        }

        if (_lanesShown < _lanes.Length - 1)
        {
            var busy = Enumerable.Range(_lanesShown + 1, _lanes.Length - 1 - _lanesShown).Count(
                i => _lanes[i].M is not null);
            _laneRows[_lanesShown].Value = $"{Fg(Label, Pad($"w{_lanesShown + 1}+", 6))}{Dim($"{_lanes.Length - 1 - _lanesShown} more lanes · {busy} busy")}";
        }

        if (_coldTotal > 0)
        {
            _coldRow.Value = ColdRow(now);
        }
    }

    private string LaneRow(int lane, long now)
    {
        var (m, start, respawning) = _lanes[lane];
        var tag = Fg(Label, Pad($"w{lane}", 6));
        if (respawning)
        {
            return $"{tag}{Fg(Gold, "↻ respawning worker")}";
        }

        if (m is null)
        {
            return tag + Dim("idle");
        }

        return $"{tag}{Dim(Pad($"#{m.Id}", 8))}{Esc(Pad(TrimLeft(Location(m), _locationWidth), _locationWidth + 1))}"
            + $"{Dim(Esc(Pad(TrimEnd(m.Operator, _operatorWidth), _operatorWidth + 1)))}{Fg(Live, Clock(now - start))}";
    }

    private static string Clock(long ms) => ms < 1000 ? $"{ms} ms" : $"{ms / 1000.0:F1}s";

    /// <summary>The cold lane. Unlike a warm lane it can hold one mutant for the better part of a minute, so it
    /// shows WHICH mutant and how long it has left before the hard kill — the oldest in flight, since that is the
    /// one the run is actually waiting on. Gold past three quarters of the budget: by then it is very likely going
    /// to time out, and saying so early is the difference between a user waiting and a user reaching for Ctrl-C.
    /// </summary>
    private string ColdRow(long now)
    {
        var tag = Fg(Label, Pad("cold", 6));
        var done = $"{_coldDone}/{_coldTotal} done";
        if (_coldInFlight.Count == 0)
        {
            if (_eta?.Pass is { } pass)
            {
                return tag + Dim($"{done} · {pass.What} {pass.Done}/{pass.Count}");
            }

            return tag + Dim(_coldDone == 0 ? $"{done} · starts as the warm lanes leave room" : done);
        }

        var oldest = _coldInFlight.OrderBy(kv => kv.Value.StartTick).First();
        var elapsedMs = now - oldest.Value.StartTick;
        var tone = _coldHardKillMs > 0 && elapsedMs > _coldHardKillMs * 3 / 4 ? Gold : Live;
        return $"{tag}{Dim(Pad($"#{oldest.Key}", 8))}{Esc(Pad(TrimLeft(oldest.Value.Where, _locationWidth), _locationWidth + 1))}"
            + $"{Dim(Pad(done, _operatorWidth + 1))}{Fg(tone, $"{elapsedMs / 1000}s")}{Dim($" / {_coldHardKillMs / 1000}s")}"
            + (_coldInFlight.Count > 1 ? Dim($"  +{_coldInFlight.Count - 1} running") : "");
    }

    // A sweep that grows past the lanes it started with (LaneSizing) has no row for the new ones: they still
    // count in the tiles and the progress line.
    private void SetLane(int lane, Mutant? m, bool respawning = false)
    {
        if (lane < _lanes.Length)
        {
            _lanes[lane] = (m, Mutato.Cli.Clock.NowMs(time), respawning);
        }
    }

    public override void WarmStarted(int lane, Mutant m)
    {
        _eta?.WarmStarted(m.Id, lane, Since(_sweepBegan).TotalMilliseconds);
        Post(() => SetLane(lane, m));
    }

    public override void WarmFinished(int lane, Mutant m, MutantStatus status, bool coopTimeout, bool hardKill,
        bool guardKill)
    {
        _eta?.WarmFinished(m.Id, lane, status == MutantStatus.Survived, Since(_sweepBegan).TotalMilliseconds);
        var (timeout, hard, guard) = Tallied(status, coopTimeout, hardKill, guardKill);
        Post(() =>
        {
            CountOutcome(status, timeout || hard || guard);
            SetLane(lane, null);
        });
    }

    // The inverse of CountOutcome for a withdrawn timeout: the mutant is going back in the queue, so the
    // progress line and the timeout tile must give it back.
    public override void WarmRequeued(int lane, Mutant m)
    {
        _eta?.WarmRequeued(m.Id);
        Post(() =>
        {
            _finished--;
            _timeoutCount--;
        });
    }

    public override void Respawn(int lane) =>
        Post(() =>
        {
            SetLane(lane, null, respawning: true);
        });

    public override void ColdQueued(Mutant m)
    {
        _eta?.ColdQueued();
        Post(() =>
        {
            _sweepTotal++;
            _coldTotal++;
            _coldVisible.Value = true;
        });
    }

    public override void ColdStarted(Mutant m)
    {
        _eta?.ColdStarted(m.Id, Since(_sweepBegan).TotalMilliseconds);
        Post(() => _coldInFlight[m.Id] = (Location(m), Mutato.Cli.Clock.NowMs(time)));
    }

    public override void ColdSuiteStarted(Mutant m) =>
        Post(() =>
        {
            if (_coldInFlight.ContainsKey(m.Id))
            {
                _coldInFlight[m.Id] = (Location(m), Mutato.Cli.Clock.NowMs(time));
            }
        });

    public override void ColdFinished(Mutant m, MutantStatus status)
    {
        _eta?.ColdFinished(m.Id, Since(_sweepBegan).TotalMilliseconds);
        Post(() =>
        {
            _coldInFlight.Remove(m.Id);
            _coldDone++;
            CountOutcome(status, timeout: false);
        });
    }

    public override void WarmPhaseDone() => _eta?.WarmPhaseDone(Since(_sweepBegan).TotalMilliseconds);

    public override async Task SweepDone()
    {
        var seconds = Since(_sweepBegan).TotalSeconds;
        Post(() =>
        {
            _sweepRunning.Value = false;
            _sweepClock.Value = $" {Dim(Seconds(seconds))} ";
            // Runs, not mutants: a warm-first mutant is one warm run and one cold one, and only the ledger knows
            // which mutants have a verdict (the results card says). No respawn count either: the lane events count
            // every recycle, and the results card's workers row carries the sweep's own figure.
            _sweepHead.Value = _aborting || _finished < _sweepTotal
                ? Step(
                    Fg(Gold, "!"),
                    "stopped",
                    $"[bold]{_finished:N0}[/] of {_sweepTotal:N0} runs done {Dim("before the run stopped")}")
                : Step(
                    Done,
                    "done",
                    $"[bold]{_finished:N0}[/] runs {Dim($"· {_warmTotal:N0} warm · {_coldTotal:N0} cold")}");
            // The border keeps a warning (the reader should see it in scrollback); anything else was progress.
            if (!_runNotes.Any(n => n.Warn))
            {
                SetFoot(null);
            }
        });
        await StopAsync();
    }

    public override void Summary(RunSummary summary)
    {
        if (_liveFailed)
        {
            foreach (var line in SummaryRenderer.Render(summary, color: false))
            {
                Console.WriteLine(line);
            }

            return;
        }

        try
        {
            Terminal.Write(ResultsCard(summary, _width > 0 ? _width : Width()));
            _summaryShown = true;
        }
        catch
        {
            _liveFailed = true;
            foreach (var line in SummaryRenderer.Render(summary, color: false))
            {
                Console.WriteLine(line);
            }

            PrintNotesPlain();
        }
    }

    private static Visual ResultsCard(RunSummary s, int width)
    {
        var (styleName, verdict) = SummaryRenderer.ScoreStyle(s);
        var color = styleName switch
        {
            "green" => Kill,
            "gold" => Gold,
            "red" => Surv,
            _ => Label,
        };
        var (score, measured) = SummaryRenderer.MeasuredScore(s);

        var scoreColumn = new VStack();
        if (measured)
        {
            foreach (var row in BigDigits(score.ToString("F1", CultureInfo.InvariantCulture) + "%", color))
            {
                scoreColumn.Children.Add(Mk(row));
            }
        }

        if (verdict.Length > 0)
        {
            scoreColumn.Children.Add(new Markup($"[{color}]{Esc(verdict)}[/]") { Wrap = true });
        }
        if (measured)
        {
            scoreColumn.Children.Add(new Markup(Dim("mutation score")) { Wrap = true });
        }

        const int scoreWidth = 28;
        // Side by side when the charts keep a bar of 8 beside the score; otherwise the charts go under it.
        var stacked = width - 4 - scoreWidth - 3 - 36 < 8;
        int barWidth = stacked ? Math.Clamp(width - 4 - 36, 6, 30) : Math.Clamp(width - 4 - scoreWidth - 3 - 36, 8, 30);
        double omax = SummaryRenderer.OutcomeMax(s);
        double pmax = Math.Max(
            Math.Max(s.BuildS, s.CoverageS),
            Math.Max(Math.Max(s.WarmS, s.AuditS), Math.Max(s.ColdS, s.RecheckS)));

        // A name past 9 columns takes them from the count's, so the bars still line up.
        string Outcome(string name, string c, int n, string note) =>
            $"[{c}]{Pad(name, 9)}[/]{n.ToString("N0", CultureInfo.CurrentCulture).PadLeft(15 - Math.Max(9, name.Length))}  {Bar(n, omax, barWidth, c)} {Dim(note)}";

        string Phase(string name, string c, double secs, string note) =>
            $"{Dim(Pad(name, 9))}{Seconds(secs),6}  {Bar(secs, pmax, barWidth, c)} {Dim(note)}";

        string Share(double v) => s.TotalS > 0 ? $"{100 * v / s.TotalS:F0}%" : "";

        var timeouts = s.Timeouts;
        var charts = new VStack(
            Mk(Outcome("killed", Kill, s.Killed, timeouts > 0 ? $"{timeouts} by timeout" : "")),
            Mk(Outcome("survived", Surv, s.Survived, "")),
            Mk(Outcome("no-cover", NoCov, s.NoCoverage, "")),
            new TextBlock(""),
            Mk(Phase("build", RunCards.Build, s.BuildS, Share(s.BuildS))),
            Mk(Phase("coverage", Cover, s.CoverageS, Share(s.CoverageS))),
            Mk(Phase("warm", Warm, s.WarmS, Share(s.WarmS))));
        if (s.Unverified > 0)
        {
            // Under survived, where the reader looks for it.
            charts.Children.Insert(2, Mk(Outcome("unverified", Gold, s.Unverified, "first touch, not in the score")));
        }
        if (s.Unconfirmed > 0)
        {
            // Under killed, after the insert above so that one's place holds.
            charts.Children.Insert(1, Mk(Outcome("unconfirmed", Gold, s.Unconfirmed, "kills, not in the score")));
        }
        if (s.ColdS > 0)
        {
            charts.Children.Add(Mk(Phase("cold", Cold, s.ColdS, "overlapped")));
        }

        if (s.AuditSampled > 0)
        {
            charts.Children.Add(Mk(Phase("audit", Cold, s.AuditS, Share(s.AuditS))));
        }

        if (s.RecheckS >= 0.05)
        {
            charts.Children.Add(Mk(Phase("rechecks", Cold, s.RecheckS, Share(s.RecheckS))));
        }

        var body = stacked
            ? new VStack(scoreColumn, new TextBlock(""), charts)
            : new VStack(new HStack(scoreColumn.MinWidth(scoreWidth).MaxWidth(scoreWidth), charts) { Spacing = 3 });
        var rows = SummaryRenderer.HeadRows(s, color: true).Concat(SummaryRenderer.TailRows(s, color: true)).ToList();
        if (rows.Count > 0)
        {
            body.Children.Add(new TextBlock(""));
        }

        foreach (var (label, text) in rows)
        {
            if (label == "report" && s.HtmlPath is { } html)
            {
                body.Children.Add(new HStack(
                    Mk($"  {Row("report", "")}"),
                    new Link(new Uri(Path.GetFullPath(html)).AbsoluteUri, html),
                    Mk(SummaryRenderer.ReportSuffix(s, color: true))));
                continue;
            }

            body.Children.Add(LabelledRow(" ", label, text, width));
        }

        var title = s.Aborted ? "results · partial" : "results";
        return Card(
            body,
            Title(title, color),
            Mk($" {Dim($"{Seconds(s.TotalS)} wall")} "),
            border: color,
            width: width);
    }

    public override void Report(string text)
    {
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (_liveFailed || !_summaryShown)
            {
                Print(line);
                continue;
            }

            // After the results card, single notes ("  note      : …", "  history   …") join the notes card;
            // anything else (a survivor dump, the audit's mutant list) prints as it comes, after the notes so far.
            if (line.Trim().Length == 0)
            {
                continue;
            }

            if (CardNote.IsContinuation(line) && _runNotes.Count > 0)
            {
                _runNotes[^1].More.Add(line.Trim());
                continue;
            }

            // Only a line with its own label: a borrowed topic would file "3 surviving mutants (test gaps):",
            // the survivor dump's header, as a note.
            if (CardNote.Parse(line) is { Labelled: true })
            {
                AddNote(_runNotes, line);
                continue;
            }

            FlushNotes();
            Print(line);
        }
    }

    private void Print(string line)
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

    /// <summary>The notes card: everything the sweep and the report tail said, once.</summary>
    private void FlushNotes()
    {
        if (_runNotes.Count == 0)
        {
            return;
        }

        if (_liveFailed)
        {
            PrintNotesPlain();
            return;
        }

        var width = _width > 0 ? _width : Width();
        var rows = new VStack();
        foreach (var note in _runNotes)
        {
            rows.Children.Add(NoteRow(note, width));
        }

        try
        {
            Terminal.Write(Card(rows, Title("notes", Label), width: width));
            _runNotes.Clear();
        }
        catch
        {
            _liveFailed = true;
            PrintNotesPlain();
        }
    }

    /// <summary>The notes no card could carry, as plain lines.</summary>
    private void PrintNotesPlain()
    {
        foreach (var note in _runNotes)
        {
            var mark = note.Warn ? "! " : "";
            Console.WriteLine(
                note.Topic.Length > 0 ? $"  {mark}{note.Topic,-9} : {note.Text}" : $"  {mark}{note.Text}");
            foreach (var more in note.More)
            {
                Console.WriteLine($"    {more}");
            }
        }

        _runNotes.Clear();
    }

    public override async Task StopAsync()
    {
        StopRegion();
        if (_summaryShown || _liveFailed)
        {
            FlushNotes();
        }

        await Task.CompletedTask;
    }

    // ---- notes -------------------------------------------------------------------------------------------------

    /// <summary>Files one line of a note: a continuation joins the note above it, anything else starts one.</summary>
    private static CardNote AddNote(List<CardNote> notes, string line)
    {
        if (CardNote.IsContinuation(line) && notes.Count > 0)
        {
            notes[^1].More.Add(line.Trim());
            return notes[^1];
        }

        var note = CardNote.Parse(line);
        notes.Add(note);
        return note;
    }

    private void RebuildNotes(VStack host, List<CardNote> notes)
    {
        host.Children.Clear();
        if (notes.Count == 0)
        {
            return;
        }

        host.Children.Add(new TextBlock(""));
        foreach (var note in notes)
        {
            host.Children.Add(NoteRow(note, _width));
        }
    }

    // ---- regions -----------------------------------------------------------------------------------------------

    private void StartRegion(Visual view, Action onFrame)
    {
        if (_liveFailed)
        {
            return;
        }

        _stopRequested = false;
        _regionActive = true;
        _liveTask = Task.Run(() =>
        {
            // The live host re-parks the cursor on the region's first cell every frame — a block over the card's
            // corner. Hidden for exactly the region's lifetime: the `using` restores it when the loop stops
            // (StopRegion joins this task on every exit path, normal, aborted or failing), so whatever prints
            // below the kept frame prints with the cursor back.
            using var cursor = CursorGuard.Hide();
            try
            {
                bool abortHooked = false;
                Terminal.Live(
                    view,
                    ctx =>
                    {
                        // The live host runs the terminal raw (ISIG off), so Ctrl-C arrives as key input, not a
                        // SIGINT — without this command the run cannot be cancelled at all. A GLOBAL command (not
                        // a KeyDown handler): key events only route to a focused visual and these cards focus
                        // nothing, while global command gestures match with FocusedElement ?? Root.
                        // (Console.CancelKeyPress covers the plain-mode / signal-delivered path.)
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
                        // Read the stop request BEFORE draining: whatever was posted before it (SweepDone's final
                        // counts, the hidden lane table) is then in this drain and in the frame that is kept.
                        var stop = _stopRequested;
                        while (_pending.TryDequeue(out var apply))
                        {
                            apply();
                        }

                        onFrame();
                        _framed = true;
                        return stop ? TerminalLoopResult.StopAndKeepVisual : TerminalLoopResult.Continue;
                    },
                    new TerminalLiveOptions { UpdateWaitDuration = TimeSpan.FromMilliseconds(33) });
            }
            catch
            {
                // Terminal refused live rendering (odd PTY, size probe failure, …): keep running headless —
                // updates apply directly from here on and the report tail degrades to plain lines. Setup lines the
                // prepare card claimed but never showed are printed now, as what they were.
                _liveFailed = true;
                if (!_framed)
                {
                    foreach (var line in _claimedPlain)
                    {
                        Console.WriteLine(line);
                    }
                }
            }
        });
    }

    /// <summary>Stop the current region, keeping its final frame, and apply anything still queued.</summary>
    private void StopRegion()
    {
        _stopRequested = true;
        if (_liveTask is { } t)
        {
            try
            {
                t.Wait();
            }
            catch { }
        }

        _liveTask = null;
        _regionActive = false;
        lock (_fallbackGate)
        {
            while (_pending.TryDequeue(out var apply))
            {
                apply();
            }
        }
    }

    private void Post(Action apply)
    {
        _pending.Enqueue(apply);
        if (_liveFailed || !_regionActive)
        {
            // No live loop draining — apply directly so counters stay truthful, one thread at a time.
            lock (_fallbackGate)
            {
                while (_pending.TryDequeue(out var a))
                {
                    a();
                }
            }
        }
    }

    private void CountOutcome(MutantStatus status, bool timeout)
    {
        _finished++;
        if (timeout)
        {
            _timeoutCount++;
        }
        else if (status == MutantStatus.Killed)
        {
            _killedCount++;
        }
        else if (status == MutantStatus.Survived)
        {
            _survivedCount++;
        }
    }

    /// <summary>Light styling for the report tail lines that don't fit a card: diff lines, file rules.</summary>
    private static string Colorize(string line)
    {
        var esc = Esc(line);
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

        if (trimmed.StartsWith("! "))
        {
            return $"[{Gold}]{esc}[/]";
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
