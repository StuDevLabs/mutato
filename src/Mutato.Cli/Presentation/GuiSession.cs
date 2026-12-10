using System.Diagnostics;
using System.Reflection;
using Mutato.Cli.Infra;

namespace Mutato.Cli.Presentation;

/// <summary>
/// A run's link to its window (<c>--gui</c>) and its recorded feed (<c>--gui-feed</c>): one per run, started once
/// the plan resolves and ended with the run's exit code (docs/run-gui/PLAN.md). Everything before the mutant
/// catalog — the build, the host — reaches the feed through here, since <see cref="RunUi"/> doesn't exist yet;
/// from the catalog on, <see cref="GuiRunUi"/> writes the rest.
/// <para>
/// It observes the run and never decides anything in it. A window that can't start, or closes, costs one line and
/// nothing else: the run's output and exit code are the same with or without it.
/// </para>
/// </summary>
internal sealed class GuiSession : IAsyncDisposable
{
    /// <summary>The run's session, or null when it asked for neither flag.</summary>
    public static GuiSession? Current
    {
        get => Volatile.Read(ref current);
        private set => Volatile.Write(ref current, value);
    }

    private static GuiSession? current;

    private readonly GuiLauncher? window;
    private readonly Lock gate = new();
    private Action<string>? noteSink;
    private Action? abort;
    private Action? stopBuild;
    private long lastBuildTick;
    private bool ended;
    /// <summary>The phases started and not yet done or failed, in the order they started.</summary>
    private readonly List<string> open = [];

    private GuiSession(GuiFeed feed, GuiLauncher? window, TimeProvider time)
    {
        Feed = feed;
        Time = time;
        this.window = window;
        feed.SinkLost += name => Say(name == GuiLauncher.SinkName
            ? "  gui: window closed; the run carries on"
            : $"  gui: feed file {name} could not be written; the run carries on");
        if (window is not null)
        {
            window.AbortRequested += () =>
            {
                // A build in progress doesn't watch the run's abort, so it's stopped as a Ctrl-C there stops it.
                if (Interlocked.Exchange(ref stopBuild, null) is { } stop)
                {
                    Say("  aborting (Abort button) — stopping the build");
                    stop();
                }
                Volatile.Read(ref abort)?.Invoke();
            };
        }
    }

    public GuiFeed Feed
    {
        get;
    }

    /// <summary>The run's clock, which the feed and the run's UI read too.</summary>
    public TimeProvider Time
    {
        get;
    }

    /// <summary>Starts the session the flags ask for, writing <c>hello</c>, or returns null when they ask for none.
    /// A window that can't start and a feed file that can't be created are each said in a line, and leave the rest.
    /// </summary>
    public static GuiSession? Start(bool window, string? feedPath, string title, int lanes, int coldSlots,
        TimeProvider time)
    {
        if (!window && feedPath is null)
        {
            return null;
        }

        var outputs = new List<(string, Stream)>();
        GuiLauncher? launched = null;
        if (window)
        {
            launched = GuiLauncher.Launch(SetupLog.Line);
            if (launched is not null)
            {
                outputs.Add((GuiLauncher.SinkName, launched.Input));
            }
        }
        if (feedPath is not null)
        {
            try
            {
                var full = Path.GetFullPath(feedPath);
                if (Path.GetDirectoryName(full) is { } dir)
                {
                    Directory.CreateDirectory(dir);
                }
                outputs.Add((feedPath, new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.Read)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
            {
                SetupLog.Line($"  gui: feed file {feedPath} not written: {e.Message}");
            }
        }
        if (outputs.Count == 0)
        {
            return null;
        }

        var session = new GuiSession(new GuiFeed(time, [.. outputs]), launched, time);
        session.Feed.Emit("hello", w =>
        {
            w.WriteNumber("schema", GuiFeed.Schema);
            w.WriteString("version", typeof(GuiSession).Assembly
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "");
            w.WriteString("title", title);
            w.WriteNumber("lanes", lanes);
            w.WriteNumber("cold_slots", coldSlots);
        });
        Current = session;
        return session;
    }

    /// <summary>Where a line about the feed goes: the run's UI once there is one, the setup log before.</summary>
    public void RouteNotes(Action<string>? sink) => Volatile.Write(ref noteSink, sink);

    /// <summary>What the window's Abort button does: the run's <see cref="AbortSignal.RequestAbort"/>, until the
    /// returned handle is disposed. That comes before the signal's own disposal, so a press after the run is over
    /// (which as a second one would exit 130) can't cut short its report.</summary>
    public IDisposable OnAbort(Action requestAbort)
    {
        Volatile.Write(ref abort, requestAbort);
        return new Unhook(() => Interlocked.CompareExchange(ref abort, null, requestAbort));
    }

    private sealed class Unhook(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    /// <summary>While a build runs, what stops it (<see cref="BuildProgress"/>'s kill, as its Ctrl-C does); null
    /// once it's over. The Abort button runs it before the run's own abort, which the build never looks at.</summary>
    public void WhileBuilding(Action? stop) => Volatile.Write(ref stopBuild, stop);

    private void Say(string line)
    {
        if (Volatile.Read(ref noteSink) is { } sink)
        {
            sink(line);
        }
        else
        {
            SetupLog.Line(line);
        }
    }

    public void Phase(string name, string state, string? detail = null)
    {
        lock (gate)
        {
            if (state == "start")
            {
                if (!open.Contains(name))
                {
                    open.Add(name);
                }
            }
            else
            {
                open.Remove(name);
            }
        }
        Feed.Emit("phase", w =>
        {
            w.WriteString("name", name);
            w.WriteString("state", state);
            if (detail is { Length: > 0 })
            {
                w.WriteString("detail", detail);
            }
        });
    }

    /// <summary>Build progress, at most ten a second: the pipe logger's callbacks run per MSBuild event, tens of
    /// thousands a build.</summary>
    public void Build(int done, int total, string project)
    {
        var now = Clock.NowMs(Time);
        var last = Interlocked.Read(ref lastBuildTick);
        // The last project's finish always goes: it is the bar's full mark.
        if (done < total && (now - last < 100 || Interlocked.CompareExchange(ref lastBuildTick, now, last) != last))
        {
            return;
        }

        Feed.Emit("build", w =>
        {
            w.WriteNumber("done", done);
            w.WriteNumber("total", total);
            w.WriteString("project", project);
        }, progress: true);
    }

    /// <summary>A setup line, as the window's notes show it.</summary>
    public void Note(string text, bool warn = false)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        Feed.Emit("note", w =>
        {
            w.WriteString("text", text.TrimEnd());
            w.WriteBoolean("warn", warn || text.TrimStart().StartsWith('!'));
        });
    }

    /// <summary>The run's last event. Without it the window reads the end of the feed as a run that died.</summary>
    public void End(int exitCode)
    {
        List<string> unfinished;
        lock (gate)
        {
            if (ended)
            {
                return;
            }
            ended = true;
            unfinished = [.. open];
        }
        // A phase still open ends with the run: the report, always, and whatever an early exit cut short.
        var state = exitCode is ExitCodes.Completed or ExitCodes.BelowBreak ? "done" : "failed";
        foreach (var name in unfinished)
        {
            Phase(name, state);
        }
        Feed.Emit("end", w => w.WriteNumber("exit_code", exitCode));
    }

    public async ValueTask DisposeAsync()
    {
        _ = Interlocked.CompareExchange(ref current, null, this);
        // The window's stdin closes with the feed: its EOF. The window itself stays open to be browsed.
        await Feed.CloseAsync(TimeSpan.FromSeconds(3));
        window?.Detach();
    }
}

/// <summary>
/// Starts <c>mutato-gui</c> beside the run (docs/run-gui/PLAN.md): <c>MUTATO_GUI</c> names it, else it is the one
/// the tool package carries in <c>gui/</c> beside mutato. Its stdin takes the feed, its stdout may say
/// <c>abort</c>, and its stderr is read and dropped so nothing it prints lands in the run's live region. It is
/// never waited on or killed: the window outlives the run, to be browsed until it is closed.
/// </summary>
internal sealed class GuiLauncher
{
    /// <summary>The feed sink the window's stdin is, by name, so a lost one reads as the window closing.</summary>
    public const string SinkName = "window";

    private readonly Process process;
    private volatile bool detached;

    private GuiLauncher(Process process)
    {
        this.process = process;
        Input = process.StandardInput.BaseStream;
        _ = Task.Run(ReadCommandsAsync);
        _ = Task.Run(DrainErrorsAsync);
    }

    /// <summary>The window's stdin.</summary>
    public Stream Input
    {
        get;
    }

    /// <summary>The window's Abort button was pressed (an <c>abort</c> line on its stdout).</summary>
    public event Action? AbortRequested;

    /// <summary>The binary <c>--gui</c> runs: <c>MUTATO_GUI</c> when set, else <c>gui/mutato-gui</c> beside mutato.
    /// </summary>
    internal static string BinaryPath(string? env, string baseDirectory) =>
        env is { Length: > 0 }
            ? Path.GetFullPath(env)
            : Path.Combine(baseDirectory, "gui", OperatingSystem.IsWindows() ? "mutato-gui.exe" : "mutato-gui");

    /// <summary>Why a window can't open here, or null when it can: a Linux session with neither display.</summary>
    internal static string? NoDisplay(Func<string, string?> env) =>
        OperatingSystem.IsLinux() && env("DISPLAY") is not { Length: > 0 } && env("WAYLAND_DISPLAY") is not
        {
            Length: > 0
        }
            ? "no display (neither DISPLAY nor WAYLAND_DISPLAY is set)"
            : null;

    /// <summary>Starts the window, or says in one line why it didn't and returns null.</summary>
    public static GuiLauncher? Launch(Action<string> say)
    {
        if (NoDisplay(Environment.GetEnvironmentVariable) is { } why)
        {
            say($"  gui: {why}; running without the window");
            return null;
        }

        string path;
        try
        {
            path = BinaryPath(EnvKnobs.Gui.Value, AppContext.BaseDirectory);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            say($"  gui: {EnvKnobs.Gui.Name} isn't a usable path ({e.Message}); running without the window");
            return null;
        }
        if (!File.Exists(path))
        {
            say(
                $"  gui: {path} not found (set {EnvKnobs.Gui.Name} to a mutato-gui binary); running without the window");
            return null;
        }

        try
        {
            EnsureExecutable(path);
            var psi = new ProcessStartInfo(path)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            // The test-host scrub list is for test processes; the window is none, but it has no use for what
            // mutato's own environment says to its workers either.
            psi.Environment.Remove(EnvKnobs.Trace.Name);
            return Process.Start(psi) is { } p ? new GuiLauncher(p) : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException
                                      or IOException or UnauthorizedAccessException)
        {
            say($"  gui: {path} didn't start: {e.Message}; running without the window");
            return null;
        }
    }

    /// <summary>A package's files don't keep their mode on Unix, so a binary unpacked from the tool package can lack
    /// its execute bit: given back here, for the user who owns it. One the user can't change is left for the start to
    /// refuse, which says why.</summary>
    private static void EnsureExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        try
        {
            var mode = File.GetUnixFileMode(path);
            if (!mode.HasFlag(UnixFileMode.UserExecute))
            {
                File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private async Task ReadCommandsAsync()
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (!detached && line.Trim() == "abort")
                {
                    AbortRequested?.Invoke();
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The window went away; nothing to read.
        }
    }

    private async Task DrainErrorsAsync()
    {
        try
        {
            while (await process.StandardError.ReadLineAsync() is not null)
            {
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The window went away; nothing to drop.
        }
    }

    /// <summary>The run is over: stop acting on what the window says, and let it be. Its process is never killed.
    /// </summary>
    public void Detach() => detached = true;
}
