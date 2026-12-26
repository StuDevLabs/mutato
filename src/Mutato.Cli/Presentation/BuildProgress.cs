using System.Diagnostics;
using Mutato.Cli.Build;
using Mutato.Cli.Tracing;
using XenoAtom.Ansi;
using XenoAtom.MsBuildPipeLogger;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Commands;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Input;

namespace Mutato.Cli.Presentation;

/// <summary>
/// Live feedback for the build phase. mutato redirects and discards the child build's
/// stdout, so between "building X …" and "built in 42.3s" the CLI is silent for however long a
/// cold graph takes — the phase most likely to read as a hang.
///
/// XenoAtom.MsBuildPipeLogger fixes that without parsing anything: a bundled netstandard2.0 logger
/// is attached to the child MSBuild over a named pipe and streams typed events back here. The
/// receiver has no Microsoft.Build dependency (its own wire types), so there is no SDK version to
/// match and no Microsoft.Build.Locator. Those events drive a one-line
/// XenoAtom.Terminal.UI live region: the first form of the run's "prepare" card (<see cref="RunCards"/>), one
/// row with a spinner, a progress line, the count and the project compiling now, and the clock in the border:
///
/// <code>
///   ╭  prepare  ─────────────────────────────────────────────────────── 8.4s  ╮
///   │ ⠹ build     ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━  3/7   MyApp.Testing             │
///   ╰─────────────────────────────────────────────────────────────────────────╯
/// </code>
///
/// The region is removed when the build ends, and <see cref="LiveRunUi"/> draws the same card in its place,
/// its build row ticked, so the run reads as one card filling in.
///
/// <para>
/// <b>The bar has an honest denominator</b>: the count of distinct project FILES seen during the
/// <i>restore</i> pass. Started (project, TFM) units would not do, since they mix in restore-pass
/// instances and TFMs that never compile. Restore walks
/// the same graph the build will, once per project rather than once per pass × TFM, and it finishes
/// before the first compile starts, so the denominator is complete and frozen by the time anything
/// can be measured against it. The numerator is the matching unit — distinct project files
/// whose CoreCompile has <i>finished</i> — so the two are the same currency and the bar cannot
/// overshoot. Restore is a superset of what gets built, so a graph that restores more than it
/// compiles leaves the bar short of full; it never claims more progress than there is.
/// </para>
///
/// <para>
/// It is <b>interactive-only</b>. Progress is a terminal affordance, not a log format: a live region
/// has nothing to say to a pipe, a CI transcript or a file, where the run is read after the fact
/// and the elapsed clock is already in the timestamps. So a plain run (<see cref="RunUi.IsPlain"/> —
/// piped, CI, NO_COLOR, --plain) attaches no logger at all rather than degrading to a heartbeat: no
/// named pipe, no extra logger inside the child MSBuild, and none of the ways an always-listening
/// pipe server can wedge someone's build, unless the run asked for a trace (<see cref="BuildTimeline"/>),
/// which reads the same events.
/// </para>
///
/// <para>
/// This is its own live region rather than part of <see cref="RunUi"/>'s: RunUi's view tree is built
/// when the mutant catalog is known, which is <i>after</i> the build that produces it. What the two
/// do share is the terminal, and the rule that only one of them may own it at a time — which is why
/// <see cref="Dispose"/> is synchronous and joins the live task before returning.
/// </para>
///
/// <para>
/// Owning the terminal is also why this holds the child process. The live host runs the terminal raw
/// (ISIG off), so a Ctrl-C during the build arrives here as a key event and never becomes a SIGINT —
/// without <see cref="Attach"/> and the abort command below, Ctrl-C would leave a cold build running
/// with no way to stop it. Same contract as the sweep's Ctrl-C: stop, tidy up, exit 130.
/// </para>
///
/// <para>
/// Two things here are load-bearing rather than stylistic. One child `dotnet build` makes <b>several</b> pipe
/// connections, not one: the logger connects on Initialize and disposes on Shutdown, once per
/// MSBuild submission, and `dotnet build -f &lt;tfm&gt;` has two because restore must run
/// TFM-agnostic. So (a) the server has to keep serving after each client leaves — which is why the
/// package reference is pinned at 2.0.0 or newer, where that is the default — and (b)
/// <see cref="Dispose"/> must call
/// <c>StopListening()</c>, because a server that accepts more clients cannot know the last one has
/// been and gone and would otherwise wait forever. Leaving a server listening but <i>unread</i> is
/// the one thing that must never happen: MSBuild blocks writing into the full buffer and the
/// user's build hangs with no error and no timeout, since PipeLogger only swallows write
/// exceptions and a blocked write isn't one.
/// </para>
/// </summary>
internal sealed class BuildProgress : IDisposable
{
    /// <summary>The bar's width: 40 on a wide card, less on a narrow one, so the glyph, label and count always fit
    /// and the project name is what gets cut.</summary>
    private readonly int _barWidth = Math.Clamp(RunCards.Width() - 4 - (RunCards.LabelWidth + 2) - 8 - 10, 10, 40);

    // The live host's coarse wait slice. Events arrive in the tens of thousands, so the callbacks
    // only bump counters; the loop callback samples them into
    // the view's State cells once a frame, which decouples redraws from MSBuild's message rate.
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(80);

    private readonly NamedPipeLoggerServer _server;
    private readonly Task _readTask;
    private readonly Task _liveTask;
    private readonly TimeProvider _time;
    private readonly long _began;
    private readonly Lock _gate = new();

    // Progress state, written by pipe-event callbacks and read once a frame by the live loop.
    // Project FILES, not (file, tfm) units: files are the currency both halves of the fraction
    // agree on (see the denominator note in the type doc).
    private readonly HashSet<string> _restoreFiles = [];
    private readonly HashSet<string> _buildFiles = [];
    private readonly HashSet<string> _compiledFiles = [];
    private int _inFlight;
    private string _current = "";

    // View state, written only by the live loop.
    private readonly State<string?> _row = new("");
    private readonly State<string?> _elapsed = new("");

    /// <summary>The run's window, told the build's progress as it goes; null without one.</summary>
    private GuiSession? _gui;

    private volatile Process? _child;
    private volatile bool _stop;
    private volatile bool _aborted;
    private bool _disposed;

    public string LoggerArgument
    {
        get;
    }

    /// <summary>The user pressed Ctrl-C (or the window's Abort) while the build was running; the child was killed.</summary>
    public bool Aborted => _aborted;

    private BuildProgress(string loggerArgument, NamedPipeLoggerServer server, bool headless, TimeProvider time)
    {
        _time = time;
        _began = time.GetTimestamp();
        LoggerArgument = loggerArgument;
        _server = server;
        Wire();
        // ReadAll drains the whole transport (it does NOT stop at the first BuildFinished, which
        // would end at the restore submission), so it is correct across submissions.
        _readTask = Task.Run(_server.ReadAll);
        _liveTask = headless ? Task.CompletedTask : Task.Run(RunLive);
    }

    /// <summary>
    /// Attach a pipe logger to the build that is about to start, or return null to leave the build
    /// exactly as it was. Null on every failure path on purpose: progress is a nicety, and a broken
    /// install (logger assembly missing from the tool package, a platform that refuses the pipe)
    /// must degrade to a silent-but-working build, never break it.
    /// </summary>
    /// <param name="plain">
    /// The run's plainness (<see cref="RunUi.IsPlain"/>). True — piped, CI, NO_COLOR or --plain —
    /// means no terminal to draw on, so nothing is attached at all.
    /// </param>
    public static BuildProgress? Start(bool plain, TimeProvider time)
    {
        // A traced build wants the logger's events whether or not there's a terminal to draw them on,
        // so it attaches with no live region. Only a run that asked for a trace pays for that, or takes
        // on the pipe risk the type doc describes.
        var timeline = RunTrace.Build;
        var headless = plain || EnvKnobs.NoBuildProgress.Value is { Length: > 0 };
        // So does the window (--gui), which shows the build's progress whatever the terminal is.
        var gui = GuiSession.Current;
        if (headless && timeline is null && gui is null)
        {
            return null;
        }

        try
        {
            // On Unix, .NET maps a named pipe to a domain socket at $TMPDIR/CoreFxPipe_<name>, capped by
            // sockaddr_un.sun_path (108 bytes on Linux, 104 on macOS/BSD, including NUL). Because
            // NamedPipeLoggerServer only binds the socket on its background reader thread, an oversized path fails
            // silently after Start() returns and leaves MSBuild's client logger waiting on its 60s connect timeout.
            // Use a short unique name and degrade cleanly before starting the server if $TMPDIR still overflows.
            var pipeName = ShortPipeName();
            if (!SocketPathFits(Path.GetTempPath(), pipeName, OperatingSystem.IsWindows(), OperatingSystem.IsLinux()))
            {
                Log($"disabled: Unix pipe socket path under '{Path.GetTempPath()}' exceeds OS limit");
                return null;
            }
            var spec = PipeLoggerServer.GetLoggerSpecification($"name={pipeName}");
            var server = new NamedPipeLoggerServer(pipeName);
            timeline?.Attach(server);
            return new BuildProgress($"/logger:{spec}", server, headless, time) { _gui = gui };
        }
        catch (Exception ex)
        {
            // Opt-in diagnostics, since the degradation is otherwise silent.
            // Same env-var convention as MUTATO_LOG / MUTATO_VERDICT_LOG.
            Log($"disabled: {ex.Message}");
            return null;
        }
    }

    internal static string ShortPipeName() => $"m-{Guid.NewGuid():N}"[..12];

    internal static bool SocketPathFits(string tempDir, string pipeName, bool isWindows, bool isLinux)
    {
        if (isWindows)
        {
            return true;
        }

        var socketPath = Path.Combine(tempDir, $"CoreFxPipe_{pipeName}");
        var maxBytes = isLinux ? 107 : 103;
        return System.Text.Encoding.UTF8.GetByteCount(socketPath) <= maxBytes;
    }

    /// <summary>
    /// Hand over the build process, so Ctrl-C can stop it. Required, not optional: the live region
    /// runs the terminal raw, so the SIGINT that would otherwise reach the child never happens.
    /// </summary>
    public void Attach(Process child)
    {
        _child = child;
        // The window's Abort button stops it too: the build never looks at the run's abort.
        _gui?.WhileBuilding(Abort);
    }

    private void Wire()
    {
        _server.ProjectStarted += e =>
        {
            if (e.ProjectFile is not { Length: > 0 } file)
            {
                return;
            }

            // Which submission this project instance belongs to. The restore pass identifies itself
            // in TargetNames — "Restore", "_GenerateRestoreGraphProjectEntry",
            // "_IsProjectRestoreSupported", … — while the build pass uses "Build"/"Rebuild"/
            // "GetTargetFrameworks"/empty. This is both the label ("restoring" vs "building") and
            // the source of the bar's denominator.
            var restore = e.TargetNames?.Contains("Restore", StringComparison.OrdinalIgnoreCase) ?? false;
            lock (_gate)
            {
                (restore ? _restoreFiles : _buildFiles).Add(file);
            }
        };

        // CoreCompile is the long pole and the only target worth naming: mutato forces
        // UseSharedCompilation=false and points Csc at csc-mutato, so each one is a fresh wrapper
        // process doing the Roslyn rewrite. It is raised even for an up-to-date project that will
        // skip the actual compile, which is what keeps the bar moving on an incremental build.
        _server.TargetStarted += e =>
        {
            if (e.TargetName != "CoreCompile" || e.ProjectFile is not { Length: > 0 } file)
            {
                return;
            }

            int done, total;
            string current;
            lock (_gate)
            {
                _inFlight++;
                _current = Path.GetFileNameWithoutExtension(file);
                (done, total, current) = (_compiledFiles.Count, Math.Max(_restoreFiles.Count, _compiledFiles.Count),
                    _current);
            }
            _gui?.Build(done, total, current);
        };

        // FINISHED, not started, is what fills the bar. A CoreCompile that has merely started is
        // the one thing on screen that is definitely not done.
        _server.TargetFinished += e =>
        {
            if (e.TargetName != "CoreCompile" || e.ProjectFile is not { Length: > 0 } file)
            {
                return;
            }

            int done, total;
            string current;
            lock (_gate)
            {
                _inFlight--;
                _compiledFiles.Add(file);
                (done, total, current) = (_compiledFiles.Count, Math.Max(_restoreFiles.Count, _compiledFiles.Count),
                    _current);
            }
            _gui?.Build(done, total, current);
        };
    }

    private void RunLive()
    {
        var view = RunCards.Card(new Markup(_row), RunCards.Title("prepare"), new Markup(_elapsed));
        // Without this the region is the whole terminal. Align.Stretch is the default and means "take all
        // available height", so a three-line card measures 40 rows tall on a 40-row window; the inline host
        // then reserves that many lines by scrolling, and everything printed above (the identity card) is
        // gone before the spinner draws its first frame. Align.Start is the honest declaration for an inline
        // region: as tall as its content. (MaxHeight does NOT fix it — Stretch outranks a maximum *desired*
        // height.)
        view.VerticalAlignment = Align.Start;

        // Same cursor rule as LiveRunUi: the live host parks a block cursor on the region,
        // so hide it for the region's lifetime. Dispose joins this task before the caller
        // prints anything (including the failure banner), so the restore always lands first.
        using var cursor = CursorGuard.Hide();
        try
        {
            var abortHooked = false;
            Terminal.Live(
                view,
                ctx =>
                {
                    // The live host runs the terminal raw (ISIG off), so Ctrl-C arrives as key
                    // input, not a SIGINT — without this command a cold build cannot be stopped at
                    // all. A GLOBAL command (not a KeyDown handler): key events only route to a
                    // focused visual and this region focuses nothing, while global command gestures
                    // match with FocusedElement ?? Root. Same shape as LiveRunUi's abort.
                    if (!abortHooked)
                    {
                        abortHooked = true;
                        ctx.App.AddGlobalCommand(new Command
                        {
                            Id = "mutato.build.abort",
                            LabelMarkup = "Abort",
                            DescriptionMarkup = "Stop the build and exit.",
                            Gesture = new KeyGesture('\u0003', TerminalModifiers.Ctrl),
                            Execute = _ => Abort(),
                        });
                    }

                    Refresh();
                    // Stop, not StopAndKeepVisual: the build line is scaffolding. What stays in
                    // scrollback is the "built in 13.6s" line the caller prints afterwards.
                    return _stop ? TerminalLoopResult.Stop : TerminalLoopResult.Continue;
                },
                new TerminalLiveOptions { UpdateWaitDuration = Tick });
        }
        catch (Exception ex)
        {
            // Terminal refused live rendering (odd PTY, size probe failure, …). The build is
            // unaffected and still has the pipe logger attached; it just goes back to being silent.
            Log($"live rendering failed: {ex.Message}");
        }
    }

    /// <summary>Sample the event counters into the view's State cells. Runs on the live loop.</summary>
    private void Refresh()
    {
        string current;
        int restore, build, compiled, inFlight;
        lock (_gate)
        {
            (current, restore, build, compiled, inFlight) =
                (_current, _restoreFiles.Count, _buildFiles.Count, _compiledFiles.Count, _inFlight);
        }

        var elapsed = _time.GetElapsedTime(_began);
        _elapsed.Value = $" {RunCards.Dim(RunCards.Seconds(elapsed.TotalSeconds))} ";
        var spin = RunCards.Fg(RunCards.Live, RunCards.SpinnerAt((long)elapsed.TotalMilliseconds).ToString());

        if (build == 0)
        {
            // Still in the restore submission. There is no denominator for restore itself — it is
            // the thing that produces one — so the bar stays empty and the count reports what the
            // graph walk has turned up so far.
            _row.Value = RunCards.Step(spin, "restore",
                $"{RunCards.Line(0, _barWidth, RunCards.Build)}  {RunCards.Dim(restore > 0 ? $"{restore} projects" : "")}");
            return;
        }

        // Denominator: distinct project files restore walked, which is a superset of what this
        // build compiles and is frozen before the first compile (type doc). Zero means there was no
        // restore submission to learn it from — a future `--no-restore` call site — and then there
        // is no bar to draw, only a count. Max() rather than the raw restore count so a graph that
        // somehow compiles more than it restored cannot drive the fraction past 1.
        // A compile that has started but not finished is somewhere between 0 and 1 done and there
        // is no way to see inside it, so it counts as half — the estimate that minimises the error
        // under a flat prior. It is also what stops a single-project graph from showing a bar that is
        // empty for the entire build and then full for the last frame. The count beside it stays discrete and reports only what is
        // genuinely finished, so the bar leading it by half a step is the visible, honest gap.
        var total = restore > 0 ? Math.Max(restore, compiled) : 0;
        var progress = total > 0 ? Math.Min(1.0, (compiled + 0.5 * inFlight) / total) : 0;
        var counts = total > 0 ? $"{compiled}/{total}" : $"{compiled}";
        _row.Value = RunCards.Step(spin, "build",
            $"{RunCards.Line(progress, _barWidth, RunCards.Build)}  {RunCards.Pad(counts, 6)}"
            + (current.Length > 0 ? RunCards.Dim(AnsiMarkup.Escape(current)) : ""));
    }

    /// <summary>Ctrl-C, or the window's Abort button: kill the build and mark the run aborted. Runs on the live
    /// loop, or on the window's reader for the button.</summary>
    private void Abort()
    {
        _aborted = true;
        // entireProcessTree: `dotnet build` is a launcher over MSBuild worker nodes and, here, over
        // csc-mutato wrapper processes. Killing only the parent leaves them compiling.
        try
        {
            _child?.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            Log($"kill failed: {ex.Message}");
        }
        _stop = true;
    }

    private static void Log(string message)
    {
        if (EnvKnobs.BuildProgressLog.Value is { Length: > 0 })
        {
            Console.Error.WriteLine($"  [build-progress] {message}");
        }
    }

    /// <summary>
    /// Stop drawing and hand the console back clean, before anything else prints. Synchronous and
    /// joining on purpose: the caller's very next act is either a plain line or a failure banner,
    /// and neither may land while the live region still owns the terminal.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stop = true;
        _gui?.WhileBuilding(null);
        try
        {
            _liveTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch { /* best-effort */ }

        // The server keeps waiting for another submission, so tell it the build it was observing is
        // over. This drains what has already been received; Dispose alone would discard it.
        // Contractually this must come AFTER the child has exited — StopListening keeps a short
        // grace period for connections the OS already queued, so a client arriving later could
        // still be accepted. Every call site disposes after WaitForExit (BuildTooling), and the
        // abort path kills the child first, so that holds.
        try
        {
            _server.StopListening();
        }
        catch (Exception ex)
        {
            Log($"stop failed: {ex.Message}");
        }
        try
        {
            _readTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch { /* best-effort */ }
        _server.Dispose();
    }
}
