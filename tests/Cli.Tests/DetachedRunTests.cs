using System.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Detached runs' state: the status file, the one-run-per-clone lock, the default scope, and the words a run's
/// exit code is reported in. Starting a real detached run needs a suite to build, so the supervisor's two halves are
/// exercised here on their own: the logged child, and the final status it writes.
/// </summary>
public class DetachedRunTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-detached-").FullName;
    readonly FakeTimeProvider time = new(DateTimeOffset.Now);

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    RunStatus Status(string id, string phase = RunPhase.Scoring, DateTimeOffset? started = null) => new()
    {
        Id = id,
        Phase = phase,
        Directory = dir,
        Scope = "all types",
        Args = ["--all"],
        StartedAt = started ?? time.GetLocalNow(),
    };

    [Test]
    public async Task A_status_reads_back_as_written_and_the_latest_run_is_found_by_its_start()
    {
        var older = RunStore.Create(dir, "20261101-000000-0000");
        RunStore.Write(older, Status("20261101-000000-0000", RunPhase.Done, time.GetLocalNow().AddHours(-2)), time);
        var newer = RunStore.Create(dir, "20261102-000000-0000");
        RunStore.Write(newer, Status("20261102-000000-0000", RunPhase.Done, time.GetLocalNow().AddHours(-1)) with
        {
            Totals = new ResultTotals { Killed = 3, Survived = 1, Score = 75 },
        }, time);

        await Assert.That(RunStore.Find(dir, null)?.Status.Id).IsEqualTo("20261102-000000-0000");
        await Assert.That(RunStore.Find(dir, "20261101-000000-0000")?.Status.Phase).IsEqualTo(RunPhase.Done);
        await Assert.That(RunStore.Find(dir, "20261102-000000-0000")?.Status.Totals?.Survived).IsEqualTo(1);
        // Nothing but a run folder's own name can be asked for.
        await Assert.That(RunStore.Find(dir, "../20261101-000000-0000")).IsNull();
        await Assert.That(Directory.GetFiles(Path.GetDirectoryName(RunStore.StatusPath(newer))!, "*.tmp")).IsEmpty();
    }

    [Test]
    public async Task The_runs_folder_hides_itself_from_git()
    {
        RunStore.Create(dir, "20261101-000000-0000");

        await Assert.That(File.ReadAllText(Path.Combine(RunStore.RunsDir(dir), ".gitignore")))
            .IsEqualTo(MutatoDir.SelfHidingRunsGitIgnore);
        await Assert.That(MutatoDir.CommittableGitIgnore).Contains("/runs/");
    }

    [Test]
    public async Task A_run_whose_process_is_gone_without_an_outcome_reads_as_failed()
    {
        // A pid that has exited: a short process of our own, waited for.
        using var gone = Process.Start(new ProcessStartInfo("dotnet", "--version") { RedirectStandardOutput = true })!;
        await gone.WaitForExitAsync();
        var status = Status("20261101-000000-0000") with { Pid = gone.Id };

        var live = RunStore.Live(status, time);

        await Assert.That(live.Phase).IsEqualTo(RunPhase.Failed);
        await Assert.That(live.Outcome!).Contains("ended unexpectedly");
        // An ended run is never second-guessed.
        await Assert.That(RunStore.Live(status with { Phase = RunPhase.Done }, time).Phase).IsEqualTo(RunPhase.Done);
    }

    [Test]
    public async Task A_run_still_starting_or_whose_process_lives_reads_as_it_is()
    {
        using var self = Process.GetCurrentProcess();
        var mine = Status("20261101-000000-0000") with
        {
            Pid = Environment.ProcessId,
            PidStartedAt = new DateTimeOffset(self.StartTime),
        };
        await Assert.That(RunStore.Live(mine, time).Phase).IsEqualTo(RunPhase.Scoring);

        // A recycled pid: the process there started long after the run's did.
        var recycled = mine with { PidStartedAt = new DateTimeOffset(self.StartTime).AddHours(-3) };
        await Assert.That(RunStore.Live(recycled, time).Phase).IsEqualTo(RunPhase.Failed);

        // No pid yet: `run --detach` is still starting it.
        await Assert.That(RunStore.Live(Status("20261101-000000-0001", RunPhase.Starting), time).Phase)
            .IsEqualTo(RunPhase.Starting);
    }

    [Test]
    public async Task A_run_with_no_pid_counts_as_starting_for_a_minute_and_then_as_failed()
    {
        var starting = Status("20261101-000000-0000", RunPhase.Starting);

        time.Advance(TimeSpan.FromSeconds(59));
        await Assert.That(RunStore.Live(starting, time).Phase).IsEqualTo(RunPhase.Starting);

        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(RunStore.Live(starting, time).Phase).IsEqualTo(RunPhase.Failed);
    }

    [Test]
    public async Task Prune_keeps_the_newest_ended_runs_and_any_run_still_going()
    {
        var start = time.GetLocalNow().AddDays(-1);
        for (var i = 0; i < RunStore.KeepEnded + 3; i++)
        {
            var id = $"20261101-{i:000000}-0000";
            RunStore.Write(RunStore.Create(dir, id), Status(id, RunPhase.Done, start.AddMinutes(i)), time);
        }
        using var self = Process.GetCurrentProcess();
        var going = RunStore.Create(dir, "20261031-000000-0000");
        RunStore.Write(going, Status("20261031-000000-0000", RunPhase.Scoring, start.AddDays(-1)) with
        {
            Pid = Environment.ProcessId,
            PidStartedAt = new DateTimeOffset(self.StartTime),
        }, time);

        RunStore.Prune(dir, time);

        var left = RunStore.List(dir).Select(r => r.Status.Id).ToList();
        await Assert.That(left.Count).IsEqualTo(RunStore.KeepEnded + 1);
        await Assert.That(left).Contains("20261031-000000-0000");
        await Assert.That(left).DoesNotContain("20261101-000000-0000");
    }

    [Test, NotInParallel("MUTATO_CACHE_DIR")]
    public async Task A_second_run_in_a_clone_is_refused_with_the_id_of_the_one_going()
    {
        var before = Environment.GetEnvironmentVariable(EnvKnobs.CacheDir.Name);
        Environment.SetEnvironmentVariable(EnvKnobs.CacheDir.Name, Path.Combine(dir, "cache"));
        try
        {
            using (var first = RunLock.TryAcquire(dir, "run-a", "/runs/run-a", TimeProvider.System, out _))
            {
                await Assert.That(first).IsNotNull();
                await Assert.That(RunLock.Holder(dir)?.Id).IsEqualTo("run-a");

                var second = RunLock.TryAcquire(dir, "run-b", "/runs/run-b", TimeProvider.System, out var holder);

                await Assert.That(second).IsNull();
                await Assert.That(holder?.Id).IsEqualTo("run-a");
            }

            // Released with its holder: the next run takes it.
            await Assert.That(RunLock.Holder(dir)).IsNull();
            using var next = RunLock.TryAcquire(dir, "run-c", "/runs/run-c", TimeProvider.System, out _);
            await Assert.That(next).IsNotNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvKnobs.CacheDir.Name, before);
        }
    }

    [Test, NotInParallel("MUTATO_CACHE_DIR")]
    public async Task Every_worktree_of_a_clone_shares_one_lock()
    {
        // A clone and a linked worktree of it, as `git worktree add` lays one out.
        var clone = Path.Combine(dir, "repo");
        var gitDir = Path.Combine(clone, ".git");
        Directory.CreateDirectory(Path.Combine(gitDir, "worktrees", "wt"));
        var worktree = Path.Combine(dir, "wt");
        Directory.CreateDirectory(worktree);
        File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {Path.Combine(gitDir, "worktrees", "wt")}\n");
        File.WriteAllText(Path.Combine(gitDir, "worktrees", "wt", "commondir"), "../..\n");

        await Assert.That(RunLock.LockPath(worktree)).IsEqualTo(RunLock.LockPath(clone));
        await Assert.That(RunLock.LockPath(dir)).IsNotEqualTo(RunLock.LockPath(clone));
    }

    [Test]
    public async Task With_no_scope_a_detached_run_mutates_the_changes_against_the_default_branch()
    {
        var gitDir = Path.Combine(dir, ".git");
        Directory.CreateDirectory(Path.Combine(gitDir, "refs", "remotes", "origin"));
        File.WriteAllText(
            Path.Combine(gitDir, "refs", "remotes", "origin", "HEAD"),
            "ref: refs/remotes/origin/trunk\n");
        var none = new DetachedRun.ScopeFlags(null, null, null, false, null);

        var (extra, label, refusal) = DetachedRun.DefaultScope(dir, none);

        await Assert.That(refusal).IsNull();
        await Assert.That(extra).IsEquivalentTo(["--since", "origin/trunk"]);
        await Assert.That(label).Contains("origin/trunk");

        // A scope given, here or in the config, or --all, is left as it is.
        await Assert.That(DetachedRun.DefaultScope(dir, none with { Files = "Parser*.cs" }).Extra).IsEmpty();
        await Assert.That(DetachedRun.DefaultScope(dir, none with { All = true }).Label).IsEqualTo("all types");
        Directory.CreateDirectory(Path.Combine(dir, MutatoDir.Name));
        File.WriteAllText(MutatoDir.ConfigPath(dir), """{ "since": "release" }""");
        await Assert.That(DetachedRun.DefaultScope(dir, none).Label).IsEqualTo("changed since release");

        // A config the run would refuse on load is refused at the start, before a run id is handed out.
        File.WriteAllText(MutatoDir.ConfigPath(dir), """{ "since": "release", "project": ["src/A.csproj"] }""");
        await Assert.That(DetachedRun.DefaultScope(dir, none).Refusal!).Contains("'project' was renamed to 'projects'");
    }

    [Test]
    public async Task The_default_branch_falls_back_to_main_and_a_clone_without_one_is_refused()
    {
        var gitDir = Path.Combine(dir, ".git");
        Directory.CreateDirectory(Path.Combine(gitDir, "refs", "heads"));
        var none = new DetachedRun.ScopeFlags(null, null, null, false, null);

        await Assert.That(DetachedRun.DefaultScope(dir, none).Refusal).IsNotNull();

        File.WriteAllText(Path.Combine(gitDir, "packed-refs"), $"{new string('a', 40)} refs/heads/main\n");
        await Assert.That(DetachedRun.DefaultScope(dir, none).Extra).IsEquivalentTo(["--since", "main"]);
    }

    [Test]
    public async Task The_start_only_flags_are_not_passed_on_to_the_run()
    {
        var detach = new System.CommandLine.Option<bool>("--detach");
        var all = new System.CommandLine.Option<bool>("--all");
        var filter = new System.CommandLine.Option<string?>("--filter");
        var run = new System.CommandLine.Command("run") { detach, all, filter };
        var root = new System.CommandLine.RootCommand { run };

        // A value given to a start-only flag goes with it; an ordinary flag's value stays.
        await Assert.That(RunCommands.ForwardedArgs(root.Parse(["run", "--detach", "true", "--all", "--filter=X"]),
            detach, all)).IsEquivalentTo(["run", "--filter", "X"]);

        // A response file is expanded first, so the flags inside it are dropped too.
        var rsp = Path.Combine(dir, "args.rsp");
        File.WriteAllText(rsp, "--detach\n--all\n--filter\nY\n");
        await Assert.That(RunCommands.ForwardedArgs(root.Parse(["run", "@" + rsp]), detach, all))
            .IsEquivalentTo(["run", "--filter", "Y"]);
    }

    [Test]
    public async Task A_new_run_never_takes_a_folder_another_start_holds()
    {
        var now = time.GetLocalNow();
        var taken = new HashSet<string>();
        for (var i = 0; i < 50; i++)
        {
            var (id, runDir) = RunStore.Reserve(dir, now, newId => Status(newId, RunPhase.Starting));
            await Assert.That(taken.Add(id)).IsTrue();
            await Assert.That(RunStore.Read(runDir)!.Id).IsEqualTo(id);
        }
    }

    [Test]
    public async Task A_cancel_is_kept_apart_from_the_status_and_read_by_the_end()
    {
        var runDir = RunStore.Create(dir, "20261101-000000-0000");
        RunStore.Write(
            runDir,
            Status("20261101-000000-0000", RunPhase.Starting, time.GetLocalNow().AddHours(-1)),
            time);

        RunStore.RequestCancel(runDir, time);

        // A run that never got going, and whose starter is gone, reads as the cancel it was.
        await Assert.That(RunStore.Live(RunStore.Read(runDir)!, time).Phase).IsEqualTo(RunPhase.Cancelled);
        // And a run that ended on the build's own failure after a cancel ends as cancelled.
        RunStore.Write(runDir, Status("20261101-000000-0000", RunPhase.Build), time);
        DetachedRun.Finish(runDir, 1, cancelRequested: false, time);
        await Assert.That(RunStore.Read(runDir)!.Phase).IsEqualTo(RunPhase.Cancelled);
    }

    [Test]
    [Arguments(0, null, RunPhase.Scoring, false, RunPhase.Done, "completed: score 75%")]
    [Arguments(2, null, RunPhase.Scoring, false, RunPhase.Done, "below the break threshold")]
    [Arguments(130, null, RunPhase.Scoring, false, RunPhase.Cancelled, "partial results are in the report")]
    [Arguments(1, RunProblem.BaselineRed, RunPhase.Baseline, false, RunPhase.Failed, "Fix the failing tests first")]
    [Arguments(1, RunProblem.BaselineEmpty, RunPhase.Baseline, false, RunPhase.Failed, "ran no tests")]
    [Arguments(1, null, RunPhase.Build, false, RunPhase.Failed, "the build or instrumentation failed")]
    [Arguments(1, null, RunPhase.Setup, false, RunPhase.Failed, "setup failed")]
    // A cancel during the build stops it with the build's own failure.
    [Arguments(1, null, RunPhase.Build, true, RunPhase.Cancelled, "cancelled")]
    [Arguments(137, null, RunPhase.Scoring, false, RunPhase.Failed, "signal 9")]
    public async Task A_finished_run_says_what_its_exit_code_means(int exitCode, string? problem, string phase,
        bool cancelled, string finalPhase, string says)
    {
        var runDir = RunStore.Create(dir, "20261101-000000-0000");
        RunStore.Write(runDir, Status("20261101-000000-0000", phase) with
        {
            Problem = problem,
            Report = phase == RunPhase.Scoring ? "/r.html" : null,
            Totals = phase == RunPhase.Scoring ? new ResultTotals { Killed = 3, Survived = 1, Score = 75 } : null,
        }, time);

        DetachedRun.Finish(runDir, exitCode, cancelled, time);

        var status = RunStore.Read(runDir)!;
        await Assert.That(status.Phase).IsEqualTo(finalPhase);
        await Assert.That(status.ExitCode).IsEqualTo(exitCode);
        await Assert.That(status.Outcome!).Contains(OperatingSystem.IsWindows() && exitCode == 137 ? "137" : says);
        await Assert.That(status.FinishedAt).IsNotNull();
    }

    // macOS lists its kernel as pid 0, whose group reads as the caller's own: signalling it would signal the
    // supervisor's whole group, the supervisor included, before it writes the run's outcome.
    [Test]
    public async Task The_reap_after_a_run_never_signals_the_supervisors_own_group()
    {
        const int supervisor = 4000;
        Func<int, int> groupOf = pid => pid switch
        {
            0 or supervisor => supervisor,
            1 => 1,
            4001 or 4002 => supervisor,
            _ => 9999,
        };

        var members = DetachedRun.GroupMembers([0, -1, 1, supervisor, 4001, 4002, 5000], supervisor, groupOf);

        await Assert.That(members).IsEquivalentTo([4001, 4002]);
    }

    [Test]
    public async Task The_processes_listed_in_the_callers_own_group_are_real_members_only()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var own = Posix.getpgid(Environment.ProcessId);
        await Assert.That(Posix.getpgid(0)).IsEqualTo(own);

        var members = DetachedRun.GroupMembers(own);

        await Assert.That(members).DoesNotContain(0);
        foreach (var pid in members)
        {
            await Assert.That(pid).IsGreaterThan(0);
        }
    }

    // A --since run with nothing in its diff must not end "completed" and nothing else, leaving only the log to say why.
    [Test, NotInParallel("run-reporter")]
    public async Task A_run_with_nothing_to_mutate_says_why_in_its_outcome()
    {
        var runDir = RunStore.Create(dir, "20261101-000000-0000");
        RunStore.Write(runDir, Status("20261101-000000-0000", RunPhase.Starting), time);
        using (var reporter = RunReporter.Start(runDir, time))
        {
            reporter.NothingToMutate("no .cs or .fs changes since main, merge-base 1a2b3c4d5e6f");
        }

        DetachedRun.Finish(runDir, ExitCodes.Completed, cancelRequested: false, time);

        var status = RunStore.Read(runDir)!;
        await Assert.That(status.Phase).IsEqualTo(RunPhase.Done);
        await Assert.That(status.Outcome).IsEqualTo(
            "completed — no mutants in scope (no .cs or .fs changes since main, merge-base 1a2b3c4d5e6f)");
    }

    [Test]
    public async Task The_supervisor_logs_every_line_the_run_prints_on_either_stream()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var log = Path.Combine(dir, "run.log");
        var psi = new ProcessStartInfo("/bin/sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("echo to-out; echo to-err >&2; exit 3");

        var (code, killed, logFailed) = await DetachedRun.RunLoggedAsync(psi, log, TimeProvider.System);

        await Assert.That(code).IsEqualTo(3);
        await Assert.That(killed).IsFalse();
        await Assert.That(logFailed).IsFalse();
        var lines = File.ReadAllLines(log);
        await Assert.That(lines).Contains("to-out");
        await Assert.That(lines).Contains("to-err");
        await Assert.That(RunStore.LogTail(dir, 1).Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_child_that_keeps_writing_after_the_run_exits_does_not_hold_the_supervisor()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var log = Path.Combine(dir, "run.log");
        var pidFile = Path.Combine(dir, "child.pid");
        var psi = new ProcessStartInfo("/bin/sh");
        psi.ArgumentList.Add("-c");
        // The child inherits the run's pipes and keeps writing to them after the run has exited.
        psi.ArgumentList.Add(
            $"(while true; do echo tick; sleep 0.05; done) & echo $! > '{pidFile}'; echo started; exit 4");
        var clock = Stopwatch.StartNew();
        try
        {
            var (code, killed, logFailed) =
                await DetachedRun.RunLoggedAsync(
                    psi,
                    log,
                    TimeProvider.System,
                    drainWait: TimeSpan.FromMilliseconds(500));

            await Assert.That(code).IsEqualTo(4);
            await Assert.That(killed).IsFalse();
            await Assert.That(logFailed).IsFalse();
            await Assert.That(clock.Elapsed).IsLessThan(TimeSpan.FromSeconds(30));
            var text = File.ReadAllText(log);
            await Assert.That(text).Contains("started");
            await Assert.That(text).Contains("stopped reading");
            // The log is closed: the child's later lines no longer reach it, and nothing throws for them.
            var length = new FileInfo(log).Length;
            await Task.Delay(300);
            await Assert.That(new FileInfo(log).Length).IsEqualTo(length);
        }
        finally
        {
            if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out var child))
            {
                try
                {
                    using var p = Process.GetProcessById(child);
                    p.Kill();
                }
                catch (ArgumentException) { }
            }
        }
    }

    [Test]
    public async Task A_run_still_going_when_the_cancel_grace_is_up_is_killed_with_what_it_started()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var log = Path.Combine(dir, "run.log");
        var psi = new ProcessStartInfo("/bin/sh");
        psi.ArgumentList.Add("-c");
        // A child of the run that would outlive it: the kill takes the whole tree.
        psi.ArgumentList.Add("sleep 60 & echo started; wait");
        using var grace = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var clock = Stopwatch.StartNew();

        var (_, killed, _) = await DetachedRun.RunLoggedAsync(psi, log, TimeProvider.System, grace.Token);

        await Assert.That(killed).IsTrue();
        await Assert.That(clock.Elapsed).IsLessThan(TimeSpan.FromSeconds(30));
        await Assert.That(File.ReadAllText(log)).Contains("killing it");
    }

    [Test]
    public async Task A_run_killed_after_the_grace_reads_as_cancelled_with_its_results_in_doubt()
    {
        var runDir = RunStore.Create(dir, "20261101-000000-0000");
        RunStore.Write(runDir, Status("20261101-000000-0000"), time);

        DetachedRun.Finish(runDir, 137, cancelRequested: true, time, killedAfterGrace: true);

        var status = RunStore.Read(runDir)!;
        await Assert.That(status.Phase).IsEqualTo(RunPhase.Cancelled);
        await Assert.That(status.Outcome!).Contains("was killed");
    }

    [Test]
    public async Task A_status_nobody_here_wrote_names_no_process_to_signal()
    {
        // A status.json checked into a repo: pid 1, no recorded start, a start time far in the future.
        var runDir = RunStore.Create(dir, "20261101-000000-0000");
        var forged = Status("20261101-000000-0000", RunPhase.Scoring, time.GetLocalNow().AddYears(5)) with { Pid = 1 };
        RunStore.Write(runDir, forged, time);

        await Assert.That(RunStore.IsAlive(forged, time)).IsFalse();
        await Assert.That(RunStore.IsAlive(forged with { Pid = null }, time)).IsFalse();
        await Assert.That(DetachedRun.IsSupervisor(forged, time)).IsFalse();
        // So cancel signals nothing: it finds the run already over.
        var after = await DetachedRun.CancelAsync(runDir, forged, TimeSpan.FromSeconds(1), backstop: true, time);
        await Assert.That(RunPhase.IsFinal(after.Phase)).IsTrue();
    }

    [Test]
    public async Task A_run_whose_log_could_not_be_written_says_so()
    {
        var runDir = RunStore.Create(dir, "20261101-000000-0000");
        RunStore.Write(runDir, Status("20261101-000000-0000"), time);

        DetachedRun.Finish(runDir, 0, cancelRequested: false, time, logFailed: true);

        await Assert.That(RunStore.Read(runDir)!.Outcome!).Contains("the log is incomplete");
    }

    [Test]
    public async Task A_refused_start_names_the_checkout_whose_run_holds_the_clone()
    {
        // The holder's run folder is in another worktree of the clone.
        using var held = RunLock.TryAcquire(dir, "20261101-000000-0000",
            Path.Combine("/elsewhere", "wt", ".mutato", "runs", "20261101-000000-0000"), TimeProvider.System, out _);

        var result = await DetachedRun.StartAsync(dir, ["run"], "all types", time);

        await Assert.That(result.Id).IsNull();
        await Assert.That(result.Refusal!).Contains("20261101-000000-0000");
        await Assert.That(result.Refusal!).Contains("started in " + Path.Combine("/elsewhere", "wt"));
    }

    [Test]
    public async Task A_log_that_cannot_be_written_keeps_the_runs_exit_code_and_says_so()
    {
        // /dev/full refuses every write with ENOSPC: a full disk, on demand.
        if (!OperatingSystem.IsLinux() || !File.Exists("/dev/full"))
        {
            return;
        }

        var psi = new ProcessStartInfo("/bin/sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("echo one; echo two >&2; exit 2");

        var (code, killed, logFailed) = await DetachedRun.RunLoggedAsync(psi, "/dev/full", TimeProvider.System);

        await Assert.That(code).IsEqualTo(2);
        await Assert.That(killed).IsFalse();
        await Assert.That(logFailed).IsTrue();
    }

    // NotInParallel: a reporter is the process's one RunReporter.Current.
    [Test, NotInParallel("run-reporter")]
    public async Task The_outcome_counts_the_mutants_a_disable_comment_took_out()
    {
        var runDir = RunStore.Create(dir, "20261101-000000-0000");
        RunStore.Write(runDir, Status("20261101-000000-0000", RunPhase.Starting), time);
        using (var reporter = RunReporter.Start(runDir, time))
        {
            reporter.Summary(new RunSummary(Scored: 2, Killed: 1, TimeoutCoop: 0, TimeoutHard: 0, Survived: 1,
                NoCoverage: 0, Score: 50, ThresholdBreak: null, ThresholdHigh: null, Workers: 1, Respawns: 0,
                WarmCovered: 2, MsPerMutant: 10, Cold: 0, BuildS: 1, CoverageS: 1, WarmS: 1, ColdS: 0, TotalS: 3,
                HardUnguarded: 0, HardGuarded: 0, DataKilled: 0, DataDenom: 0, AuditS: 0, AuditSampled: 0,
                AuditDiverged: 0, AuditFlaky: 0, SuiteIdempotent: true, FirstTouchFound: 0, FirstTouchRerouted: 0,
                CandidatesCollected: 0, CandidatesKept: 0, CandidateFilesReverted: 0, HtmlPath: null));
            // The summary never sees them: the results bring the count.
            reporter.WriteResults(new RunResults
            {
                Totals = new ResultTotals { Killed = 1, Survived = 1, Ignored = 2, Score = 50 },
            });
        }

        DetachedRun.Finish(runDir, ExitCodes.Completed, cancelRequested: false, time);

        var status = RunStore.Read(runDir)!;
        await Assert.That(status.Totals!.Ignored).IsEqualTo(2);
        await Assert.That(status.Outcome).IsEqualTo(
            "completed: score 50% (1 killed, 1 survived, 0 with no coverage); 2 ignored by disable comments");
    }

    // NotInParallel: a reporter is the process's one RunReporter.Current.
    [Test, NotInParallel("run-reporter")]
    public async Task A_suites_name_shows_only_with_its_own_sweeps_counts()
    {
        var runDir = RunStore.Create(dir, "20261101-000000-0000");
        RunStore.Write(runDir, Status("20261101-000000-0000", RunPhase.Starting), time);
        using var reporter = RunReporter.Start(runDir, time);
        reporter.Catalog(10);
        reporter.SweepStarted(4, 0, new SweepEta(new Dictionary<int, double>(), 0, 0, 1, TimeProvider.System));
        reporter.WarmFinished();

        // The next suite is named before its sweep starts: the counts still shown are the last suite's.
        reporter.Suite("2/2 Other.Tests");
        reporter.Enter(RunPhase.Baseline);
        await Assert.That(RunStore.Read(runDir)!.Progress!.Suite).IsNull();

        reporter.SweepStarted(6, 0, new SweepEta(new Dictionary<int, double>(), 0, 0, 1, TimeProvider.System));
        var progress = RunStore.Read(runDir)!.Progress!;
        await Assert.That(progress.Suite).IsEqualTo("2/2 Other.Tests");
        await Assert.That(progress.WarmDone).IsEqualTo(0);
        await Assert.That(progress.WarmTotal).IsEqualTo(6);
    }

    // NotInParallel: a reporter is the process's one RunReporter.Current.
    [Test, NotInParallel("run-reporter")]
    public async Task The_reporter_keeps_the_status_current_through_the_runs_events()
    {
        var runDir = RunStore.Create(dir, "20261101-000000-0000");
        RunStore.Write(runDir, Status("20261101-000000-0000", RunPhase.Starting), time);

        using (var reporter = RunReporter.Start(runDir, time))
        {
            await Assert.That(RunStore.Read(runDir)!.Phase).IsEqualTo(RunPhase.Setup);
            reporter.Enter(RunPhase.Build);
            await Assert.That(RunStore.Read(runDir)!.Phase).IsEqualTo(RunPhase.Build);
            reporter.Problem(RunProblem.BaselineRed);
            await Assert.That(reporter.DefaultHtmlReport).StartsWith(runDir);
            // The report's path is given out only once the report is written.
            await Assert.That(RunStore.Read(runDir)!.Report).IsNull();
            reporter.ReportWritten(reporter.DefaultHtmlReport);
            await Assert.That(RunStore.Read(runDir)!.Report).IsEqualTo(reporter.DefaultHtmlReport);
        }

        var status = RunStore.Read(runDir)!;
        await Assert.That(status.Problem).IsEqualTo(RunProblem.BaselineRed);
        await Assert.That(RunReporter.Current).IsNull();
    }

    [Test]
    public async Task A_status_reads_as_a_person_would_want_it()
    {
        var runDir = RunStore.Create(dir, "20261101-000000-0000");
        var status = Status("20261101-000000-0000") with
        {
            Pid = Environment.ProcessId,
            PidStartedAt = new DateTimeOffset(Process.GetCurrentProcess().StartTime),
            Progress = new RunProgress { Mutants = 40, WarmDone = 10, WarmTotal = 30, ColdDone = 1, ColdTotal = 4 },
            Eta = "~3m left",
        };

        var lines = RunCommands.Describe(
            RunStatusView.Of(runDir, status, time),
            dir,
            status.StartedAt.AddMinutes(2)).ToList();

        await Assert.That(lines[0]).StartsWith("run 20261101-000000-0000: scoring");
        await Assert.That(lines).Contains("  progress : 10/30 warm, cold 1/4, ~3m left");
    }
}
