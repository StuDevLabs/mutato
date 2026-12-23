using System.Diagnostics;
using System.Reflection;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Setup;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Records;

/// <summary>
/// Detached runs: a mutate run started in the background, which outlives whatever started it (a shell, an
/// agent's MCP server) and writes its state to <c>.mutato/runs/&lt;id&gt;/</c>, where every other command reads it.
///
/// Three processes take part. <c>mutato run --detach</c> writes the run's first status, starts the supervisor and
/// returns once the supervisor has the clone's lock. The supervisor (hidden <c>supervise</c> command) leads its own
/// session and process group, holds the lock for the run's life, captures every line the run and its children print
/// into <c>run.log</c>, and writes the final status from the run's exit code, even when the run dies by a signal.
/// The run itself is the ordinary pipeline in <c>--plain</c> mode with <c>--run-dir</c>, which keeps the status
/// current through <see cref="RunReporter"/>.
/// </summary>
internal static class DetachedRun
{
    /// <summary>The flags that scope what a run mutates. A detached run given none of them, here or in the config, is
    /// scoped to the working tree's changes against the default branch.</summary>
    public sealed record ScopeFlags(string? Since, string? Files, string? Filter, bool All, string? Config);

    /// <summary>What a detached run should add to its flags for scope, and how to describe it; a refusal when no
    /// scope can be found.</summary>
    internal static (IReadOnlyList<string> Extra, string Label, string? Refusal) DefaultScope(string repoDir,
        ScopeFlags flags)
    {
        var (_, config, problem) = MutationConfig.Peek(flags.Config, repoDir);
        if (problem is not null)
        {
            // The run would refuse it on load; say so now rather than hand back the id of a run that fails at once.
            return ([], "", problem);
        }
        var since = flags.Since ?? config?.Since;
        var files = flags.Files ?? (config?.Files is { Length: > 0 } globs ? string.Join(',', globs) : null);
        var filter = flags.Filter ?? config?.Filter;
        if (since is not null || files is not null || filter is not null)
        {
            var label = (filter, files) switch
            {
                ({ } f, { } g) => $"{f} in {g}",
                ({ } f, null) => f,
                (null, { } g) => g,
                _ => null,
            };
            if (since is not null)
            {
                label = label is null ? $"changed since {since}" : $"{label}, changed since {since}";
            }
            return ([], label!, null);
        }

        if (flags.All)
        {
            return ([], "all types", null);
        }

        return HistoryStore.DefaultBranch(repoDir) is { } branch
            ? (["--since", branch], $"changed since {branch} (the default scope)", null)
            : ([], "", "no default branch found to scope the run to (a detached run with no scope mutates only the "
                + "changes against it). Pass --since <ref>, --files or --filter, or --all for the whole repo.");
    }

    /// <summary>How long <c>mutato cancel</c> waits for a run to wind down before killing what's left of it.</summary>
    public static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(60);

    /// <summary>How long a start waits for the supervisor to take the lock.</summary>
    private static readonly TimeSpan StartWait = TimeSpan.FromSeconds(45);

    /// <summary>The result of a start: the new run, or why it wasn't started.</summary>
    public sealed record StartResult(string? Id, string? RunDir, string? Refusal, RunLockInfo? Holder = null);

    /// <summary>
    /// Starts a detached run in <paramref name="repoDir"/> with the mutate flags <paramref name="args"/> (no
    /// <c>--detach</c>), described as <paramref name="scope"/>. Refused, naming the run already going, when the clone
    /// has one.
    /// </summary>
    public static async Task<StartResult> StartAsync(string repoDir, IReadOnlyList<string> args, string scope,
        TimeProvider time, RecheckTarget? recheck = null)
    {
        repoDir = PathCanon.Full(repoDir);
        if (RunLock.Holder(repoDir) is { } holder)
        {
            return Refused(holder);
        }

        RunStore.Prune(repoDir, time);
        var now = time.GetLocalNow();
        var (id, runDir) = RunStore.Reserve(repoDir, now, newId => new RunStatus
        {
            Id = newId,
            Phase = RunPhase.Starting,
            Directory = repoDir,
            Scope = scope,
            Args = args,
            StartedAt = now,
            Recheck = recheck,
        });

        var psi = SelfPsi(repoDir);
        psi.ArgumentList.Add(SuperviseCommand);
        psi.ArgumentList.Add(runDir);
        // The supervisor speaks to nobody: its stdio is closed off from the starter's (an MCP server's stdout is the
        // protocol), and on Windows it gets a console of its own instead of the starter's.
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        Process supervisor;
        try
        {
            supervisor = Process.Start(psi) ?? throw new InvalidOperationException("no process");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return NotStarted(runDir, $"the run could not be started: {e.Message}", time);
        }

        using (supervisor)
        {
            supervisor.StandardInput.Close();
            // Returns once the supervisor holds the lock (it moves the run past Starting), or has been refused it.
            var started = time.GetTimestamp();
            while (time.GetElapsedTime(started) < StartWait)
            {
                if (RunStore.Read(runDir) is { } s && s.Phase != RunPhase.Starting)
                {
                    if (s.Problem == RunProblem.Refused)
                    {
                        TryDelete(runDir);
                        return Refused(RunLock.Holder(repoDir) ?? new RunLockInfo { Id = "?", RunDir = "?" });
                    }
                    return RunPhase.IsFinal(s.Phase) && s.Phase != RunPhase.Done
                        ? new StartResult(null, runDir, s.Outcome ?? "the run didn't start")
                        : new StartResult(id, runDir, null);
                }
                if (supervisor.HasExited)
                {
                    return NotStarted(runDir,
                        $"the run's supervisor exited (code {supervisor.ExitCode}) before the run started", time);
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100), time);
            }

            // A supervisor that never answered must not start the run later, behind a start that said it failed.
            try
            {
                supervisor.Kill(entireProcessTree: true);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return NotStarted(runDir, $"the run's supervisor didn't start within {StartWait.TotalSeconds:F0}s", time);
        }
    }

    /// <summary>A start that failed before its supervisor took over: the run folder says so, and so does the start.
    /// </summary>
    private static StartResult NotStarted(string runDir, string why, TimeProvider time)
    {
        if (RunStore.Read(runDir) is { } s)
        {
            RunStore.Write(runDir, s with
            {
                Phase = RunPhase.Failed,
                FinishedAt = time.GetLocalNow(),
                ExitCode = ExitCodes.NoResult,
                Outcome = why,
            }, time);
        }
        return new StartResult(null, runDir, $"{why} (see {RunStore.StatusPath(runDir)})");
    }

    /// <summary>The refusal names the checkout the run is in: the lock is the clone's, but the run's folder, which
    /// <c>status</c> and <c>cancel</c> read, is in the worktree that started it.</summary>
    private static StartResult Refused(RunLockInfo holder) =>
        new(null, null, $"a mutato run is already going in this clone: {holder.Id}"
            + (CheckoutOf(holder.RunDir) is { } checkout
                ? $", started in {checkout}. From there, mutato status --wait follows it and mutato cancel stops it"
                    + " (the MCP tools take it as their path)"
                : ". Wait for it (mutato status --wait) or stop it (mutato cancel) first")
            + ".", holder);

    /// <summary>The repo directory of a run folder (<c>&lt;repo&gt;/.mutato/runs/&lt;id&gt;</c>).</summary>
    private static string? CheckoutOf(string runDir) =>
        runDir is { Length: > 1 } && Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(runDir)))
            is { Length: > 0 } repo
            ? repo
            : null;

    public const string SuperviseCommand = "supervise";

    /// <summary>
    /// The supervisor: leads a new session (Unix) so nothing that ends the starter's ends the run, takes the clone's
    /// lock, runs the pipeline with its output captured to the log, and writes the final status.
    /// </summary>
    public static async Task<int> SuperviseAsync(string runDir, TimeProvider time)
    {
        if (!OperatingSystem.IsWindows())
        {
            // Not a group leader (the starter forked it), so this succeeds: a new session and process group, with no
            // controlling terminal, that a cancel can signal as one.
            _ = Posix.setsid();
        }
        var run = RunStore.Read(runDir);
        if (run is null)
        {
            return 1;
        }

        var cancels = 0;
        // A cancel signals the whole group, this process included: the run winds itself down, and this one waits for
        // it, killing whatever is still running once the grace is up. Only the first cancel arms the kill: a second
        // one must not push it back. On Windows no signal reaches the group, so the supervisor watches for the request
        // and kills the run at once.
        using var killAfterGrace = new CancellationTokenSource(Timeout.InfiniteTimeSpan, time);

        void Cancelled()
        {
            if (Interlocked.Exchange(ref cancels, 1) == 0)
            {
                killAfterGrace.CancelAfter(OperatingSystem.IsWindows() ? TimeSpan.Zero : CancelGrace);
            }
        }

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Cancelled();
        };
        using var watchForCancel = OperatingSystem.IsWindows()
            ? time.CreateTimer(_ =>
            {
                if (RunStore.CancelRequested(runDir))
                {
                    Cancelled();
                }
            }, null, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500))
            : null;

        RunLock? held;
        RunLockInfo? holder;
        try
        {
            held = RunLock.TryAcquire(run.Directory, run.Id, runDir, time, out holder);
        }
        catch (NotSupportedException e)
        {
            RunStore.Write(runDir, run with
            {
                Phase = RunPhase.Failed,
                FinishedAt = time.GetLocalNow(),
                ExitCode = ExitCodes.NoResult,
                Outcome = $"not started: {e.Message}, so mutato can't keep to one run at a time",
            }, time);
            return ExitCodes.NoResult;
        }
        using var releaseOnExit = held;
        if (held is null)
        {
            RunStore.Write(runDir, run with
            {
                Phase = RunPhase.Failed,
                Problem = RunProblem.Refused,
                FinishedAt = time.GetLocalNow(),
                ExitCode = ExitCodes.NoResult,
                Outcome = $"refused: run {holder?.Id ?? "?"} is already going in this clone",
            }, time);
            return ExitCodes.NoResult;
        }

        // A cancel that came while the run was still starting, before there was a process to interrupt.
        if (RunStore.CancelRequested(runDir))
        {
            RunStore.Write(runDir, run with
            {
                Phase = RunPhase.Cancelled,
                CancelRequested = true,
                FinishedAt = time.GetLocalNow(),
                Outcome = "cancelled before the run started",
            }, time);
            return ExitCodes.Aborted;
        }

        using var self = Process.GetCurrentProcess();
        RunStore.Write(runDir, run with
        {
            Phase = RunPhase.Setup,
            Pid = Environment.ProcessId,
            PidStartedAt = new DateTimeOffset(self.StartTime),
        }, time);

        // Again now that the pid is out: a cancel that read the status just before it saw no process to signal, and
        // relies on this.
        if (RunStore.CancelRequested(runDir))
        {
            RunStore.Write(runDir, (RunStore.Read(runDir) ?? run) with
            {
                Phase = RunPhase.Cancelled,
                CancelRequested = true,
                FinishedAt = time.GetLocalNow(),
                Outcome = "cancelled before the run started",
            }, time);
            return ExitCodes.Aborted;
        }

        var psi = SelfPsi(run.Directory);
        foreach (var a in run.Args)
        {
            psi.ArgumentList.Add(a);
        }
        psi.ArgumentList.Add("--plain");
        psi.ArgumentList.Add(RunDirOption);
        psi.ArgumentList.Add(runDir);
        // An interrupt sent before the run's process started misses it; the run reads the cancel request itself as it
        // starts (RunReporter), so nothing is forwarded from here, and nothing is signalled twice.
        var (exitCode, killed, logFailed) =
            await RunLoggedAsync(psi, RunStore.LogPath(runDir), time, killAfterGrace.Token);
        // Nothing the run started outlives it: the lock is only given up once its process group is empty.
        if (!OperatingSystem.IsWindows() && await ReapGroupAsync(time) is > 0 and var reaped)
        {
            AppendLog(runDir, $"mutato: stopped {reaped} process(es) the run left behind");
        }
        Finish(runDir, exitCode, Volatile.Read(ref cancels) == 1, time, killed, logFailed);
        return exitCode;
    }

    /// <summary>How long the supervisor keeps reading a run's output after the run has exited.</summary>
    private static readonly TimeSpan DrainWait = TimeSpan.FromSeconds(10);

    /// <summary>Stops every process left in the supervisor's process group (the run's group: everything the run
    /// started that didn't make its own), SIGTERM first and SIGKILL for what ignores it; how many there were.</summary>
    private static async Task<int> ReapGroupAsync(TimeProvider time)
    {
        var group = Environment.ProcessId;
        var seen = 0;
        foreach (var signal in new[] { Posix.SIGTERM, Posix.SIGKILL })
        {
            var left = GroupMembers(group);
            if (left.Count == 0)
            {
                break;
            }
            seen = Math.Max(seen, left.Count);
            foreach (var pid in left)
            {
                _ = Posix.kill(pid, signal);
            }
            var signalled = time.GetTimestamp();
            while (time.GetElapsedTime(signalled) < TimeSpan.FromSeconds(5) && GroupMembers(group).Count > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), time);
            }
        }
        return seen;
    }

    /// <summary>The processes running now in process group <paramref name="group"/>, other than its leader.</summary>
    internal static List<int> GroupMembers(int group)
    {
        var pids = new List<int>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                pids.Add(p.Id);
            }
        }
        return GroupMembers(pids, group, Posix.getpgid);
    }

    /// <summary>The processes among <paramref name="pids"/> in process group <paramref name="group"/>, other than its
    /// leader: the ones a reap may signal.</summary>
    /// <remarks>Only positive pids count. macOS lists its kernel as pid 0, and <c>getpgid(0)</c> is the caller's own
    /// group, so pid 0 looks like a member; but <c>kill(0, …)</c> signals the caller's whole group, the supervisor with
    /// it, which then dies before it can write the run's outcome.</remarks>
    internal static List<int> GroupMembers(IEnumerable<int> pids, int group, Func<int, int> groupOf) =>
        pids.Where(pid => pid > 0 && pid != group && groupOf(pid) == group).ToList();

    private static void AppendLog(string runDir, string line)
    {
        try
        {
            File.AppendAllText(RunStore.LogPath(runDir), line + Environment.NewLine);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The hidden flag that makes a mutate run report to a run folder.</summary>
    public const string RunDirOption = "--run-dir";

    /// <summary>Runs <paramref name="psi"/> with its stdout and stderr appended, line by line, to
    /// <paramref name="logPath"/>; its exit code, or <see cref="ExitCodes.NoResult"/> when it couldn't start. When
    /// <paramref name="kill"/> fires first, the process and everything it started are killed, and Killed says so.
    /// Output is read for at most <paramref name="drainWait"/> (default <see cref="DrainWait"/>) after the process
    /// exits.
    /// </summary>
    internal static async Task<(int ExitCode, bool Killed, bool LogFailed)> RunLoggedAsync(ProcessStartInfo psi,
        string logPath, TimeProvider time, CancellationToken kill = default, TimeSpan? drainWait = null)
    {
        var drainFor = drainWait ?? DrainWait;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        var log = new StreamWriter(
            new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            AutoFlush = true,
        };
        var gate = new Lock();
        var logFailed = false;
        var closed = false;
        (int ExitCode, bool Killed) result;
        try
        {
            result = await RunAsync();
        }
        finally
        {
            // Closed under the gate: an output callback still in flight after the run's process is disposed writes
            // nothing once this is set. And a log that can't be flushed must not keep the supervisor from writing the
            // run's outcome.
            lock (gate)
            {
                closed = true;
            }
            try
            {
                await log.DisposeAsync();
            }
            catch (IOException)
            {
                logFailed = true;
            }
        }
        // Read after the close, which can be the first write to fail.
        return (result.ExitCode, result.Killed, logFailed);

        async Task<(int, bool)> RunAsync()
        {
            void Line(string? line)
            {
                if (line is null)
                {
                    return;
                }
                lock (gate)
                {
                    // A full disk must not stop the draining: a pipe nobody reads would stall the run.
                    if (logFailed || closed)
                    {
                        return;
                    }
                    try
                    {
                        log.WriteLine(line);
                    }
                    catch (IOException)
                    {
                        logFailed = true;
                    }
                }
            }

            Process? p;
            try
            {
                p = Process.Start(psi);
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Line($"mutato: could not start the run: {e.Message}");
                return (ExitCodes.NoResult, false);
            }
            if (p is null)
            {
                Line("mutato: could not start the run");
                return (ExitCodes.NoResult, false);
            }

            using (p)
            {
                var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                p.EnableRaisingEvents = true;
                p.Exited += (_, _) => exited.TrySetResult();
                if (p.HasExited)
                {
                    exited.TrySetResult();
                }
                p.StandardInput.Close();
                p.OutputDataReceived += (_, e) => Line(e.Data);
                p.ErrorDataReceived += (_, e) => Line(e.Data);
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                var killed = false;
                await using (kill.Register(() =>
                {
                    // A run that ended as the grace ran out was not killed, and keeps the outcome it earned.
                    if (p.HasExited)
                    {
                        return;
                    }
                    killed = true;
                    Line(
                        $"mutato: the run didn't stop within {CancelGrace.TotalSeconds:F0}s of the cancel: killing it");
                    try
                    {
                        p.Kill(entireProcessTree: true);
                    }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        // Already gone.
                    }
                }))
                {
                    await exited.Task;
                }
                // The output ends when every process holding the pipes has gone. A child the run left running can hold them
                // open after the run exits; past a short drain the supervisor stops reading rather than wait on it.
                using var drain = new CancellationTokenSource(drainFor, time);
                try
                {
                    await p.WaitForExitAsync(drain.Token);
                }
                catch (OperationCanceledException)
                {
                    Line(
                        $"mutato: the run's output was still open {drainFor.TotalSeconds:F0}s after it exited; stopped reading");
                }
                return (p.ExitCode, killed);
            }
        }
    }

    /// <summary>Writes the run's final status from its exit code, over what the run itself last wrote.</summary>
    internal static void Finish(string runDir, int exitCode, bool cancelRequested, TimeProvider time,
        bool killedAfterGrace = false, bool logFailed = false)
    {
        var last = RunStore.Read(runDir);
        if (last is null)
        {
            return;
        }

        cancelRequested |= last.CancelRequested || RunStore.CancelRequested(runDir);
        var phase = exitCode switch
        {
            ExitCodes.Completed or ExitCodes.BelowBreak => RunPhase.Done,
            ExitCodes.Aborted => RunPhase.Cancelled,
            _ when cancelRequested || killedAfterGrace => RunPhase.Cancelled,
            _ => RunPhase.Failed,
        };
        // A recheck's findings are kept as they are now: read again later, a source edited since would change them.
        if (last.Recheck is { } recheck)
        {
            last = last with
            {
                Recheck = recheck with { Found = MutantQueries.RecheckItems(runDir, last with { Phase = phase }) },
            };
        }
        RunStore.Write(runDir, last with
        {
            Phase = phase,
            ExitCode = exitCode,
            Outcome = (killedAfterGrace
                ? OperatingSystem.IsWindows()
                    ? "cancelled: the run's processes were killed, so no partial report was written"
                    : $"cancelled: the run didn't stop within {CancelGrace.TotalSeconds:F0}s of the cancel and was killed; the partial results may be missing"
                : Outcome(last, exitCode, cancelRequested))
                + MutantQueries.RecheckSummary(runDir, last)
                + (logFailed ? " (the log is incomplete: writing it failed)" : ""),
            FinishedAt = time.GetLocalNow(),
            Eta = null,
            CancelRequested = cancelRequested,
        }, time);
    }

    /// <summary>What a run's exit code means, in words, with what to do about it: the exit-code table
    /// (<see cref="ExitCodes"/>), made specific by how far the run got.</summary>
    internal static string Outcome(RunStatus last, int exitCode, bool cancelRequested)
    {
        var counts = last.Totals is { } c
            ? (ExitCodes.LeftOutOnly(c.Killed, c.Survived, c.NoCoverage, c.Unverified + c.Unconfirmed)
                ? RunOutcome.NoVerifiedScore(c.Unverified, c.Unconfirmed)
                : $"score {c.Score:0.#}%")
              + $" ({c.Killed} killed, {c.Survived} survived, {c.NoCoverage} with no coverage"
              + (c.Timeouts > 0 ? $", {c.Timeouts} timed out" : "") + ")"
              + (last.Diff is { } d ? $"; {char.ToLowerInvariant(d.Label[0])}{d.Label[1..]}" : "")
              + (c.Unverified > 0 ? $"; {RunOutcome.UnverifiedNote(c.Unverified)}" : "")
              + (c.Unconfirmed > 0 ? $"; {RunOutcome.UnconfirmedNote(c.Unconfirmed)}" : "")
              + (c.Ignored > 0 ? $"; {c.Ignored} ignored by disable comments" : "")
            : null;
        return exitCode switch
        {
            ExitCodes.Completed => counts is not null
                ? last.BreakExcused is { } excused ? $"completed, {excused}: {counts}" : $"completed: {counts}"
                : last.NothingToMutate is { } why
                    ? $"completed — {(last.Diff is null ? "no mutants in scope" : "nothing to mutate in the diff")} ({why})"
                    : "completed",
            ExitCodes.BelowBreak => $"completed, below the break threshold: {counts ?? "see the report"}",
            // A cancel that stopped the build ends it with the build's own failure, not 130.
            _ when exitCode == ExitCodes.Aborted || cancelRequested => last.Report is not null
                ? $"cancelled: the partial results are in the report{(counts is null ? "" : $" ({counts})")}"
                : "cancelled before any mutant was scored",
            ExitCodes.NoResult => last.Problem switch
            {
                RunProblem.BaselineRed =>
                    "baseline red: the tests fail with no mutation at all, so no verdict could be trusted. Fix the failing tests first (the log names them)",
                RunProblem.BaselineEmpty =>
                    "the baseline ran no tests: check the test project and any --test-class selection",
                RunProblem.SelectorMiss =>
                    $"no result: a selector names nothing in the code, so nothing was run: {last.SelectorMiss} Fix it and start the run again",
                RunProblem.BaselineReachedNothing =>
                    "the baseline was green but no test reached any mutant: check that the test adapter runs the tests in process, and that the tests call into the target",
                _ => last.Phase switch
                {
                    RunPhase.Setup or RunPhase.Starting =>
                        "no result: setup failed (a bad flag or config, or no target or test project found; see the log)",
                    RunPhase.Build =>
                        "no result: the build or instrumentation failed (see the log)",
                    _ => "no result: nothing scored can be trusted (see the log)",
                },
            },
            _ when !OperatingSystem.IsWindows() && exitCode > 128 =>
                $"the run's process was killed by signal {exitCode - 128}"
                + (exitCode - 128 == 9 ? " (out of memory, or a hard kill)" : "") + "; see the log",
            _ => $"the run's process exited with code {exitCode} (see the log)",
        };
    }

    /// <summary>
    /// Stops a running run the way Ctrl-C stops one in a terminal: an interrupt to its whole process group, after
    /// which it reports its partial results and exits; its supervisor kills whatever is still running after
    /// <see cref="CancelGrace"/>. Waits up to <paramref name="wait"/> for the run to end, and returns the status as it
    /// then stands. With <paramref name="backstop"/>, a run still going after the wait (its supervisor gone deaf) is
    /// killed outright. On Windows, where there is no group to interrupt, the supervisor kills the run's process tree
    /// as soon as it sees the request, and no partial report is written.
    /// </summary>
    public static async Task<RunStatus> CancelAsync(string runDir, RunStatus status, TimeSpan wait, bool backstop,
        TimeProvider time, CancellationToken ct = default)
    {
        if (RunPhase.IsFinal(status.Phase) || !RunStore.IsAlive(status, time))
        {
            return RunStore.Live(status, time);
        }

        // The request is written down first, apart from the status the run writes: a run still starting has no
        // process to interrupt yet, and its supervisor reads this before it starts the run.
        RunStore.RequestCancel(runDir, time);
        var asked = time.GetTimestamp();
        // A run still starting: its supervisor reads the request before it starts the run, and if it published its pid
        // just before the request was written, the pid is signalled below like any other.
        // Not ended by the caller's token: the request is already written, and a supervisor that published its pid just
        // before reading it would otherwise run on without the interrupt.
        while (status.Pid is null && !RunPhase.IsFinal(status.Phase) && time.GetElapsedTime(asked) < wait)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), time, CancellationToken.None);
            status = RunStore.Live(RunStore.Read(runDir) ?? status, time);
        }
        if (status.Pid is not { } pid || RunPhase.IsFinal(status.Phase))
        {
            return RunStore.Live(status, time);
        }
        // Only a process that is this run's supervisor is signalled: what status.json says is checked first.
        if (!IsSupervisor(status, time))
        {
            return RunStore.Live(status, time);
        }
        var remaining = wait - time.GetElapsedTime(asked);

        // On Windows the supervisor sees the request and kills the run itself, keeping the clone's lock until the run's
        // processes have gone.
        if (!OperatingSystem.IsWindows())
        {
            _ = Posix.kill(-pid, Posix.SIGINT);
        }
        var now = await WaitAsync(runDir, status, remaining, time, ct);
        // Only a wait that ran its course kills: a caller that stopped waiting leaves the rest to the supervisor.
        if (backstop && !ct.IsCancellationRequested && !RunPhase.IsFinal(now.Phase))
        {
            // Checked again: the run may have ended since the last look, or its pid may now be another process's.
            var fresh = RunStore.Read(runDir) ?? now;
            if (RunPhase.IsFinal(fresh.Phase) || fresh.Pid != pid || !IsSupervisor(fresh, time))
            {
                return RunStore.Live(fresh, time);
            }
            if (OperatingSystem.IsWindows())
            {
                KillTree(pid);
            }
            else
            {
                _ = Posix.kill(-pid, Posix.SIGKILL);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(500), time, CancellationToken.None);
            // The supervisor was killed with the rest, so nothing else will write this; unless it got there first.
            fresh = RunStore.Read(runDir) ?? fresh;
            if (!RunPhase.IsFinal(fresh.Phase))
            {
                RunStore.Write(runDir, Ended(fresh,
                    $"cancelled: the run didn't stop within {wait.TotalSeconds:F0}s of the cancel and was killed; the partial results may be missing",
                    time), time);
            }
            now = RunStore.Read(runDir) ?? fresh;
        }
        return RunStore.Live(now, time);
    }

    /// <summary>Whether the status's pid is the run's own supervisor, as far as can be told without trusting the file:
    /// alive, started when the status says, and (on Unix) the leader of its own process group, as a supervisor is.
    /// </summary>
    internal static bool IsSupervisor(RunStatus status, TimeProvider time) =>
        status.Pid is { } pid && RunStore.IsAlive(status, time)
        && (OperatingSystem.IsWindows() || Posix.getpgid(pid) == pid);

    private static RunStatus Ended(RunStatus s, string outcome, TimeProvider time) => s with
    {
        Phase = RunPhase.Cancelled,
        CancelRequested = true,
        FinishedAt = time.GetLocalNow(),
        Eta = null,
        Outcome = outcome,
    };

    /// <summary>Waits up to <paramref name="wait"/> for the run to end; the status as it then stands.</summary>
    public static async Task<RunStatus> WaitAsync(string runDir, RunStatus status, TimeSpan wait,
        TimeProvider time, CancellationToken ct = default)
    {
        var started = time.GetTimestamp();
        var live = RunStore.Live(status, time);
        while (!RunPhase.IsFinal(live.Phase) && time.GetElapsedTime(started) < wait && !ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(
                    TimeSpan.FromMilliseconds(
                        Math.Min(500, Math.Max(1, (wait - time.GetElapsedTime(started)).TotalMilliseconds))),
                    time, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            live = RunStore.Live(RunStore.Read(runDir) ?? live, time);
        }
        return live;
    }

    private static void KillTree(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            p.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>mutato relaunching itself: <c>dotnet exec Mutato.Cli.dll</c>.</summary>
    private static ProcessStartInfo SelfPsi(string workingDir)
    {
        var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, WorkingDirectory = workingDir };
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        return psi;
    }

    private static void TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
