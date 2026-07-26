using System.Diagnostics;
using XenoAtom.MsBuildPipeLogger;

namespace Mutato.Cli;

/// <summary>
/// Live feedback for the build phase (#158). mutato redirects and discards the child build's
/// stdout, so between "building X …" and "built in 42.3s" the CLI is silent for however long a
/// cold graph takes — the phase most likely to read as a hang.
///
/// XenoAtom.MsBuildPipeLogger fixes that without parsing anything: a bundled netstandard2.0 logger
/// is attached to the child MSBuild over a named pipe and streams typed events back here. The
/// receiver has no Microsoft.Build dependency (its own wire types), so there is no SDK version to
/// match and no Microsoft.Build.Locator.
///
/// This deliberately stays OUTSIDE the <see cref="RunUi"/> boundary. RunUi's live region is one
/// static view tree built when the mutant catalog is known, and it runs the terminal raw —
/// hoisting it over the build would mean a second view tree, a mid-flight swap, and making
/// BuildTooling's hard-exit failure path safe against a raw-mode terminal. The build phase wants
/// none of that: it scrolls, it has no denominator, and one rewritten line says everything.
///
/// <para>
/// It is also <b>interactive-only</b>. Progress is a terminal affordance, not a log format: a
/// rewritten line has nothing to say to a pipe, a CI transcript or a file, where the run is read
/// after the fact and the elapsed clock is already in the timestamps. So a plain run
/// (<see cref="RunUi.IsPlain"/> — piped, CI, NO_COLOR, --plain) attaches no logger at all rather
/// than degrading to a heartbeat: no named pipe, no extra logger inside the child MSBuild, and
/// none of the ways an always-listening pipe server can wedge someone's build. Non-interactive
/// runs build exactly as they did before #158.
/// </para>
///
/// <para>
/// Two things here are load-bearing rather than stylistic, both learned by hanging real builds
/// (see experiments/E35_BuildProgress). One child `dotnet build` makes <b>several</b> pipe
/// connections, not one: the logger connects on Initialize and disposes on Shutdown, once per
/// MSBuild submission, and `dotnet build -f &lt;tfm&gt;` has two because restore must run
/// TFM-agnostic. So (a) the server has to keep serving after each client leaves — the vendored
/// build does that by default — and (b) <see cref="Dispose"/> must call
/// <c>StopListening()</c>, because a server that accepts more clients cannot know the last one has
/// been and gone and would otherwise wait forever. Leaving a server listening but <i>unread</i> is
/// the one thing that must never happen: MSBuild blocks writing into the full buffer and the
/// user's build hangs with no error and no timeout, since PipeLogger only swallows write
/// exceptions and a blocked write isn't one.
/// </para>
/// </summary>
public sealed class BuildProgress : IDisposable
{
    // Redraw cadence. Events arrive in the tens of thousands (a 4-project Polly build emits ~31k),
    // so drawing from the event callback would tie console writes to MSBuild's message rate; the
    // callbacks only bump counters and a ticker renders from them.
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);

    private readonly NamedPipeLoggerServer _server;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readTask;
    private readonly Task _drawTask;
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private readonly Lock _gate = new();

    // Distinct (project file, TargetFramework) pairs — the honest unit of build progress. A project
    // FILE is not one: MSBuild raises ProjectStarted once per pass per TFM, so a 4-project graph
    // reports ~172 of them. Multi-targeted projects genuinely compile once per TFM, and (file, tfm)
    // is what lines up 1:1 with a CoreCompile.
    private readonly HashSet<string> _units = [];
    private readonly HashSet<string> _restoreUnits = [];
    private string _current = "";
    private int _compiled;
    private int _lastDrawnWidth;
    private bool _finished;

    public string LoggerArgument { get; }

    private BuildProgress(string loggerArgument, NamedPipeLoggerServer server)
    {
        LoggerArgument = loggerArgument;
        _server = server;
        Wire();
        // ReadAll drains the whole transport (it does NOT stop at the first BuildFinished, which
        // would end at the restore submission), so it is correct across submissions.
        _readTask = Task.Run(_server.ReadAll);
        _drawTask = Task.Run(DrawLoopAsync);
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
    public static BuildProgress? Start(bool plain)
    {
        if (plain || Environment.GetEnvironmentVariable("MUTATO_NO_BUILD_PROGRESS") is { Length: > 0 })
        {
            return null;
        }

        try
        {
            // Let the library mint the name: on Unix a named pipe is a domain socket at
            // $TMPDIR/CoreFxPipe_<name> and the whole path is capped (104 chars), which on macOS
            // leaves ~40 for the name. A hand-rolled "mutato-build-{guid:N}" was 105 and threw.
            var pipeName = PipeLoggerServer.CreateUniquePipeName("mutato-");
            var spec = PipeLoggerServer.GetLoggerSpecification($"name={pipeName}");
            var server = new NamedPipeLoggerServer(pipeName);
            return new BuildProgress($"/logger:{spec}", server);
        }
        catch (Exception ex)
        {
            // Opt-in diagnostics: silent degradation is what once hid the socket-path limit above.
            // Same env-var convention as CSC_MUT_LOG / MUTATO_VERDICT_LOG.
            Log($"disabled: {ex.Message}");
            return null;
        }
    }

    private void Wire()
    {
        _server.ProjectStarted += e =>
        {
            if (e.ProjectFile is not { Length: > 0 } file)
            {
                return;
            }

            var tfm = e.GlobalProperties?.FirstOrDefault(p => p.Name == "TargetFramework").Value;
            // Which submission this project instance belongs to. The restore pass identifies itself
            // in TargetNames — "Restore", "_GenerateRestoreGraphProjectEntry",
            // "_IsProjectRestoreSupported", … — while the build pass uses "Build"/"Rebuild"/
            // "GetTargetFrameworks"/empty. Without this the label reads "restoring" well into the
            // build, because `current` stays empty until the first CoreCompile.
            var restore = e.TargetNames?.Contains("Restore", StringComparison.OrdinalIgnoreCase) ?? false;
            lock (_gate)
            {
                (restore ? _restoreUnits : _units).Add($"{file}|{tfm}");
            }
        };

        // CoreCompile is the long pole and the only target worth naming: mutato forces
        // UseSharedCompilation=false and points Csc at csc-mutato, so each one is a fresh wrapper
        // process doing the Roslyn rewrite.
        _server.TargetStarted += e =>
        {
            if (e.TargetName != "CoreCompile" || e.ProjectFile is not { Length: > 0 } file)
            {
                return;
            }

            lock (_gate)
            {
                _compiled++;
                _current = Path.GetFileNameWithoutExtension(file);
            }
        };
    }

    private async Task DrawLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Tick, _cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            Draw();
        }
    }

    private void Draw()
    {
        string current;
        int units, restoreUnits, compiled;
        lock (_gate)
        {
            if (_finished)
            {
                return;
            }

            (current, units, restoreUnits, compiled) = (_current, _units.Count, _restoreUnits.Count, _compiled);
        }

        if (units == 0 && restoreUnits == 0)
        {
            return;   // nothing has started yet; "0 projects" is noise, not news
        }

        // No "x/y" here, deliberately. There is no honest denominator: the started-unit count
        // includes restore-pass instances and TFMs this build will never compile, so a 4-project
        // graph reports 17 and then compiles 8. A bar that reads 1/17 and stops at 8/17 is worse
        // than a plain count. (A real denominator would have to be cached from the previous run.)
        var what = (current, units) switch
        {
            ({ Length: > 0 }, _) => $"compiling {current}{(compiled > 1 ? $" ({compiled - 1} done)" : "")}",
            (_, > 0) => $"building {units} projects",
            _ => $"restoring {restoreUnits} projects",
        };

        var line = $"  {what}  {_sw.Elapsed.TotalSeconds:F0}s";
        var width = SafeWidth();
        if (line.Length > width - 1)
        {
            line = line[..(width - 1)];
        }

        lock (_gate)
        {
            if (_finished)
            {
                return;
            }

            // Pad to the previous line's length so a shortening line doesn't leave a tail of the
            // old one behind; \r-only (no newline) keeps it to a single row.
            Console.Write("\r" + line.PadRight(_lastDrawnWidth));
            _lastDrawnWidth = line.Length;
        }
    }

    private static void Log(string message)
    {
        if (Environment.GetEnvironmentVariable("MUTATO_BUILD_PROGRESS_LOG") is { Length: > 0 })
        {
            Console.Error.WriteLine($"  [build-progress] {message}");
        }
    }

    private static int SafeWidth()
    {
        try { return Console.WindowWidth > 0 ? Console.WindowWidth : 80; }
        catch { return 80; }   // no window (odd PTY / detached): assume something sane
    }

    /// <summary>Stop drawing and hand the console back clean, before anything else prints.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_finished)
            {
                return;
            }

            _finished = true;
            if (_lastDrawnWidth > 0)
            {
                Console.Write("\r" + new string(' ', _lastDrawnWidth) + "\r");
            }
        }

        _cts.Cancel();
        try { _drawTask.Wait(TimeSpan.FromSeconds(1)); } catch { /* best-effort */ }

        // The server keeps waiting for another submission, so tell it the build it was observing is
        // over. This drains what has already been received; Dispose alone would discard it.
        try { _server.StopListening(); } catch (Exception ex) { Log($"stop failed: {ex.Message}"); }
        try { _readTask.Wait(TimeSpan.FromSeconds(2)); } catch { /* best-effort */ }
        _server.Dispose();
        _cts.Dispose();
    }
}
