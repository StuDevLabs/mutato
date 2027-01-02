using Mutato.Gui.Model;

using XenoAtom.UI;
using XenoAtom.UI.Controls;
using XenoAtom.UI.Text;

namespace Mutato.Gui;

internal enum Appearance
{
    System,
    Light,
    Dark,
}

/// <summary>Which of the run's notes the log shows: all of them, the warnings, or a stage's.</summary>
internal readonly record struct NoteFilter(Stage? Stage, bool OnlyWarnings)
{
    public static NoteFilter All => default;

    public static NoteFilter Warnings => new(null, OnlyWarnings: true);

    public static NoteFilter Of(Stage stage) => new(stage, OnlyWarnings: false);

    public string Label => this switch
    {
        { OnlyWarnings: true } => "Warnings",
        { Stage: { } stage } => stage.ToString(),
        _ => "Run log",
    };

    public bool Takes(Note note) => (!OnlyWarnings || note.Warn) && (Stage is not { } stage || note.Stage == stage);
}

/// <summary>
/// What the window is looking at: the run model, and which file, mutant and notes are open. The model is plain data, so
/// this keeps a signal beside it: a function that reads <see cref="Model"/> runs again after each delivery from the
/// feed, and one that reads a file through <see cref="Follow"/> only when that file's mutants changed.
/// </summary>
internal sealed class RunView
{
    private readonly RunModel _model = new();
    private readonly Inbox _inbox;
    private readonly LiveState<long> _arrivals = new(0);
    private readonly State<long> _deliveries = new(0);
    private readonly State<int> _catalog = new(0);
    private readonly State<SourceFile?> _file = new(null);
    private readonly State<Mutant?> _selected = new(null);
    private readonly State<int> _openings = new(0);
    private readonly State<double> _now = new(0);
    private readonly Action? _abort;
    private readonly double _speed;
    private State<long>[] _versions = [];
    private IReadOnlyList<SourceFile> _files = [];
    private long _arrived;
    private long _lastDelivery;
    private string? _toShow;
    private UITimer? _clock;

    /// <param name="speed">How many times faster than real time the feed arrives, for the clocks between two lines; 0
    /// when it's loaded at once.</param>
    /// <param name="abort">Asks mutato to abort, when it's there to ask.</param>
    /// <param name="show">Opens the first file whose path contains this, once the catalog names one.</param>
    public RunView(double speed = 0, Action? abort = null, string? show = null)
    {
        (_speed, _abort, _toShow) = (speed, abort, show);
        _inbox = new Inbox(() => _arrivals.Set(Interlocked.Increment(ref _arrived)));
    }

    /// <summary>Where the feed's reader leaves its lines, on whichever thread it runs.</summary>
    public Inbox Inbox => _inbox;

    /// <summary>Reads the colours of a file's code; away from the UI thread, as a long file takes a while.</summary>
    public Func<SourceFile, Task<IReadOnlyList<TextColorSpan>[]>> ReadColors
    {
        get; init;
    } =
        static file => Task.Run(() => Highlighter.Read(file));

    public RunModel Model
    {
        get
        {
            _ = _deliveries.Value;
            return _model;
        }
    }

    /// <summary>The catalog's files. Only a new catalog runs a function that reads this again.</summary>
    public IReadOnlyList<SourceFile> Files
    {
        get
        {
            _ = _catalog.Value;
            return _files;
        }
    }

    /// <summary>Whether the map has files to show; a function that reads this skips the deliveries that don't change it.
    /// </summary>
    public bool HasFiles => Files.Count > 0;

    /// <summary>Feed time now: the last line's time plus however long ago it arrived, until the run is over.</summary>
    public double NowMs => _now.Value;

    /// <summary>The open file, or null on the map.</summary>
    public SourceFile? File => _file.Value;

    public Mutant? Selected => _selected.Value;

    /// <summary>Goes up each time a file or a mutant is opened, so that the source scrolls to it. Selecting one that is
    /// on the screen already leaves the source where it is.</summary>
    public int Openings => _openings.Value;

    public State<NoteFilter?> Log
    {
        get;
    } = new(null);

    public State<Appearance> Appearance
    {
        get;
    } = new(Gui.Appearance.System);

    /// <summary>How many times abort was asked for: the second asks mutato to kill.</summary>
    public State<int> Aborts
    {
        get;
    } = new(0);

    public bool CanAbort => _abort is not null && !Model.IsFinished;

    /// <summary>Starts taking what the feed delivers, once a frame, for as long as <paramref name="window"/> is open.
    /// </summary>
    public void Attach(Window window)
    {
        _clock = new UITimer(TimeSpan.FromMilliseconds(100), Tick) { IsRepeating = true };
        _lastDelivery = Application.Current.TimeProvider.GetTimestamp();
        if (_speed > 0)
        {
            _clock.Start();
        }
        window.Closed += (_, _) => _clock.Stop();
        window.Watch(() => _arrivals.Value, _ => TakeAll());
    }

    /// <summary>Marks the caller as following <paramref name="file"/>'s mutants.</summary>
    public void Follow(SourceFile file)
    {
        _ = _catalog.Value;
        if (file.Index < _versions.Length)
        {
            _ = _versions[file.Index].Value;
        }
    }

    public void OpenMap() => _file.Value = null;

    /// <summary>Opens <paramref name="file"/> on the mutant already selected in it, or else its first survivor.</summary>
    public void Open(SourceFile file)
    {
        if (_selected.Peek()?.File != file)
        {
            _selected.Value = file.Mutants.FirstOrDefault(static m => m.Status == MutantStatus.Survived);
        }
        _file.Value = file;
        _openings.Value++;
    }

    public void Open(Mutant mutant)
    {
        _selected.Value = mutant;
        _file.Value = mutant.File;
        _openings.Value++;
    }

    public void Select(Mutant? mutant) => _selected.Value = mutant;

    public void Toggle(NoteFilter filter) => Log.Value = Log.Peek() == filter ? null : filter;

    public void NextAppearance()
    {
        Appearance.Value = Appearance.Peek() switch
        {
            Gui.Appearance.System => Gui.Appearance.Light,
            Gui.Appearance.Light => Gui.Appearance.Dark,
            _ => Gui.Appearance.System,
        };
        ApplyAppearance();
    }

    public void ApplyAppearance()
    {
        var app = Application.Current;
        _ = Appearance.Peek() switch
        {
            Gui.Appearance.Light => app.Use(Palette.LightTheme),
            Gui.Appearance.Dark => app.Use(Palette.DarkTheme),
            _ => app.Use(light: Palette.LightTheme, dark: Palette.DarkTheme),
        };
    }

    public void Abort()
    {
        Aborts.Value++;
        _abort?.Invoke();
    }

    private void TakeAll()
    {
        var (lines, badLines, isEnd) = _inbox.TakeAll();
        if (lines.Count == 0 && badLines == 0 && !isEnd)
        {
            return;
        }
        foreach (var line in lines)
        {
            _model.Apply(line);
        }
        _model.AddBadLines(badLines);
        if (isEnd && !_model.IsFinished)
        {
            _model.End();
        }

        if (!ReferenceEquals(_files, _model.Files))
        {
            _files = _model.Files;
            _versions = [.. _files.Select(static f => new State<long>(f.Version))];
            (_file.Value, _selected.Value) = (null, null);
            _catalog.Value++;
        }
        for (var i = 0; i < _versions.Length; i++)
        {
            _versions[i].Value = _files[i].Version;
        }
        _deliveries.Value++;
        _lastDelivery = Application.Current.TimeProvider.GetTimestamp();
        Tick();
        ShowWanted();
    }

    private void Tick()
    {
        if (_model.IsFinished || _speed == 0)
        {
            _now.Value = _model.NowMs;
            _clock?.Stop();
            return;
        }
        var since = Application.Current.TimeProvider.GetElapsedTime(_lastDelivery);
        _now.Value = _model.NowMs + (since.TotalMilliseconds * _speed);
    }

    private void ShowWanted()
    {
        if (_toShow is null
            || _files.FirstOrDefault(f => f.Path.Contains(_toShow, StringComparison.Ordinal)) is not { } file)
        {
            return;
        }
        _toShow = null;
        Open(file);
        _selected.Value ??= file.Mutants.FirstOrDefault();
    }
}
