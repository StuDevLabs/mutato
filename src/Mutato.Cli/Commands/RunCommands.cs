using System.CommandLine;
using System.Text.Json;
using Mutato.Cli.History;
using Mutato.Cli.Records;
using Mutato.Cli.Setup;
using Mutato.Cli.Sweep;

namespace Mutato.Cli.Commands;

/// <summary>A run's status as <c>mutato status --json</c> prints it: the run state, as it stands, with where to find
/// the rest, and the end of the log when the run failed (usually the error).</summary>
internal sealed record RunStatusView
{
    public required RunStatus Run
    {
        get; init;
    }
    public required bool Running
    {
        get; init;
    }
    public required string RunDir
    {
        get; init;
    }
    public required string Log
    {
        get; init;
    }
    public IReadOnlyList<string>? LogTail
    {
        get; init;
    }
    /// <summary>For a recheck: each mutant it was for, as the earlier run saw it and as this one does.</summary>
    public IReadOnlyList<RecheckItem>? Recheck
    {
        get; init;
    }

    public static RunStatusView Of(string runDir, RunStatus status)
    {
        var live = RunStore.Live(status);
        return new RunStatusView
        {
            Run = live,
            Running = !RunPhase.IsFinal(live.Phase),
            RunDir = runDir,
            Log = RunStore.LogPath(runDir),
            LogTail = live.Phase == RunPhase.Failed ? RunStore.LogTail(runDir) : null,
            Recheck = MutantQueries.RecheckItems(runDir, live),
        };
    }
}

/// <summary>
/// The detached-run commands: starting a run with <c>--detach</c>, and <c>status</c> and <c>cancel</c>, which
/// read and act on the run state under <c>.mutato/runs/</c>. The MCP server's tools call the same pieces.
/// </summary>
internal static class RunCommands
{
    /// <summary>The flags that scope what a run mutates. A detached run given none of them, here or in the config, is
    /// scoped to the working tree's changes against the default branch.</summary>
    public sealed record ScopeFlags(string? Since, string? Files, string? Filter, bool All, string? Config);

    /// <summary>What a detached run should add to its flags for scope, and how to describe it; a refusal when no
    /// scope can be found.</summary>
    internal static (IReadOnlyList<string> Extra, string Label, string? Refusal) DefaultScope(string repoDir,
        ScopeFlags flags)
    {
        var config = MutationConfig.TryPeek(flags.Config, repoDir);
        if (config?.RenamedKeyErrors() is { Count: > 0 } renamed)
        {
            // The run would refuse it on load; say so now rather than hand back the id of a run that fails at once.
            return ([], "", $"the config uses renamed keys ({string.Join("; ", renamed)})");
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

    /// <summary><c>mutato run --detach</c>: the flags as parsed (a response file expanded, <c>--x=y</c> split), minus
    /// the start's own options and any values given to them, so the run sees exactly the rest.</summary>
    internal static IReadOnlyList<string> ForwardedArgs(ParseResult pr, params Option[] startOnly)
    {
        var dropped = new HashSet<System.CommandLine.Parsing.Token>(ReferenceEqualityComparer.Instance);
        foreach (var option in startOnly)
        {
            foreach (var result in pr.CommandResult.Children.OfType<System.CommandLine.Parsing.OptionResult>()
                .Where(r => r.Option == option))
            {
                if (result.IdentifierToken is { } identifier)
                {
                    dropped.Add(identifier);
                }
                foreach (var t in result.Tokens)
                {
                    dropped.Add(t);
                }
            }
        }
        return [.. pr.Tokens.Where(t => !dropped.Contains(t)).Select(t => t.Value)];
    }

    /// <summary>Starts a detached run in <paramref name="repoDir"/> with the mutate flags <paramref name="args"/>,
    /// scoped by default as <see cref="DefaultScope"/> says: the one start both the CLI and the MCP server use.</summary>
    public static (DetachedRun.StartResult Result, string Label) Start(string repoDir, IReadOnlyList<string> args,
        ScopeFlags flags)
    {
        var (extra, label, refusal) = DefaultScope(repoDir, flags);
        return refusal is not null
            ? (new DetachedRun.StartResult(null, null, refusal), label)
            : (DetachedRun.Start(repoDir, [.. args, .. extra], label), label);
    }

    public static int StartDetached(IReadOnlyList<string> args, ScopeFlags flags)
    {
        var repoDir = Directory.GetCurrentDirectory();
        var (result, label) = Start(repoDir, args, flags);
        if (result.Refusal is { } why)
        {
            Console.Error.WriteLine($"mutato: {why}");
            return ExitCodes.NoResult;
        }

        // The id alone on stdout, so a script can take it; the rest is for a person.
        Console.WriteLine(result.Id);
        Console.Error.WriteLine($"mutato: started run {result.Id} ({label})");
        Console.Error.WriteLine($"  follow : mutato status {result.Id} --wait 60");
        Console.Error.WriteLine($"  log    : {Path.GetRelativePath(repoDir, RunStore.LogPath(result.RunDir!))}");
        return ExitCodes.Completed;
    }

    public static Command BuildStatusCommand()
    {
        var id = new Argument<string?>("id")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "the run (default: the latest)"
        };
        var wait = new Option<int?>("--wait")
        {
            Description = "wait up to this many seconds for the run to end, then report (returns as soon as it ends)",
        };
        var json = new Option<bool>("--json") { Description = "print the run state as JSON" };
        var cmd = new Command("status",
            "Report on a detached run (mutato run --detach): its phase, progress and time left, and once it has ended, "
          + "its outcome in words. Reads .mutato/runs/ in the current directory; with no id, the latest run.")
        { id, wait, json };
        cmd.SetAction(async (pr, ct) =>
        {
            var repoDir = Directory.GetCurrentDirectory();
            if (RunStore.Find(repoDir, pr.GetValue(id)) is not var (dir, status))
            {
                Console.Error.WriteLine(pr.GetValue(id) is { } missing
                    ? $"mutato: no run {missing} under {RunStore.RunsDir(repoDir)}"
                    : $"mutato: no detached runs under {RunStore.RunsDir(repoDir)}");
                return ExitCodes.NoResult;
            }

            if (pr.GetValue(wait) is { } seconds and > 0)
            {
                status = await DetachedRun.WaitAsync(dir, status, TimeSpan.FromSeconds(seconds), ct);
            }
            Print(RunStatusView.Of(dir, status), pr.GetValue(json));
            return ExitCodes.Completed;
        });
        return cmd;
    }

    public static Command BuildCancelCommand()
    {
        var id = new Argument<string?>("id")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "the run (default: the one going in this clone, else the latest)",
        };
        var json = new Option<bool>("--json") { Description = "print the run state as JSON" };
        var cmd = new Command("cancel",
            "Stop a detached run as Ctrl-C stops one in a terminal: it finishes the mutants in flight and writes its "
          + "partial results, which stay readable. What's still running a minute later is killed.")
        { id, json };
        cmd.SetAction(async (pr, ct) =>
        {
            var repoDir = Directory.GetCurrentDirectory();
            var found = pr.GetValue(id) is { } given ? RunStore.Find(repoDir, given) : Running(repoDir);
            if (found is not var (dir, status))
            {
                Console.Error.WriteLine("mutato: no detached run to cancel");
                return ExitCodes.NoResult;
            }

            if (RunPhase.IsFinal(RunStore.Live(status).Phase))
            {
                Console.Error.WriteLine($"mutato: run {status.Id} has already ended");
                Print(RunStatusView.Of(dir, status), pr.GetValue(json));
                return ExitCodes.Completed;
            }

            Console.Error.WriteLine($"mutato: stopping run {status.Id}…");
            // The supervisor kills what's left after its grace; the wait outlasts it, and only then kills outright.
            status = await DetachedRun.CancelAsync(dir, status, DetachedRun.CancelGrace + TimeSpan.FromSeconds(30),
                backstop: true, ct);
            Print(RunStatusView.Of(dir, status), pr.GetValue(json));
            return ExitCodes.Completed;
        });
        return cmd;
    }

    public static Command BuildSurvivorsCommand()
    {
        var id = new Argument<string?>("id")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "the run (default: the latest)"
        };
        var files = new Option<string[]>("--files")
        {
            Description = "only mutants in source files matching these globs (repeatable or comma-separated; the --files rule)"
        };
        var group = new Option<string?>("--group")
        { Description = "one group only: survived, untrusted or noCoverage (default: a page of each)" };
        var offset = new Option<int>("--offset") { Description = "skip this many in each group" };
        var limit = new Option<int>("--limit")
        {
            Description = $"at most this many per group (default {RunQueries.DefaultLimit}, at most {RunQueries.MaxLimit})",
            DefaultValueFactory = _ => RunQueries.DefaultLimit,
        };
        var json = new Option<bool>("--json") { Description = "print the page as JSON" };
        var cmd = new Command("survivors",
            "List a detached run's survivors, a page at a time: each with its handle, file:line, operator, the change, "
          + "the containing member and the covering tests. Mutants no test reaches, and verdicts mutato doesn't stand "
          + "behind (never scored, timed out), are listed as their own groups.")
        { id, files, group, offset, limit, json };
        cmd.SetAction(pr =>
        {
            var (page, error) = RunQueries.Survivors(Directory.GetCurrentDirectory(), pr.GetValue(id),
                CliApp.Joined(pr.GetValue(files)), pr.GetValue(group), pr.GetValue(offset), pr.GetValue(limit));
            if (page is null)
            {
                Console.Error.WriteLine($"mutato: {error}");
                return ExitCodes.NoResult;
            }
            if (pr.GetValue(json))
            {
                Console.WriteLine(JsonSerializer.Serialize(page, RunQueriesJsonContext.Default.SurvivorsPage));
            }
            else
            {
                foreach (var line in RunQueries.Describe(page))
                {
                    Console.WriteLine(line);
                }
            }
            return ExitCodes.Completed;
        });
        return cmd;
    }

    public static Command BuildSetupCommand()
    {
        var json = new Option<bool>("--json") { Description = "print the setup as JSON" };
        var cmd = new Command("setup",
            "Show what a run here would use, without building anything: the config, the targets and test projects "
          + "(from the config, or discovered), whether the tests reference Mutato.Testing, what a detached run with no "
          + "scope would mutate, and any run in progress.")
        { json };
        cmd.SetAction(pr =>
        {
            var setup = RunQueries.DescribeSetup(Directory.GetCurrentDirectory());
            if (pr.GetValue(json))
            {
                Console.WriteLine(JsonSerializer.Serialize(setup, RunQueriesJsonContext.Default.SetupDescription));
            }
            else
            {
                foreach (var line in RunQueries.Describe(setup))
                {
                    Console.WriteLine(line);
                }
            }
            return ExitCodes.Completed;
        });
        return cmd;
    }

    public static Command BuildMutantCommand()
    {
        var handle = new Argument<string>("handle") { Description = "the mutant's handle, as survivors lists it" };
        var run = new Option<string?>("--run") { Description = "the run to read (default: the newest that has it)" };
        var json = new Option<bool>("--json") { Description = "print the mutant as JSON" };
        var cmd = new Command("mutant",
            "Show one mutant of a detached run in full: the change as a diff with context, the verdict and why, any "
          + "trust note, and the covering tests with their unmutated durations.")
        { handle, run, json };
        cmd.SetAction(pr =>
        {
            var (detail, error) = MutantQueries.Mutant(Directory.GetCurrentDirectory(), pr.GetValue(handle)!,
                pr.GetValue(run));
            if (detail is null)
            {
                Console.Error.WriteLine($"mutato: {error}");
                return ExitCodes.NoResult;
            }
            if (pr.GetValue(json))
            {
                Console.WriteLine(JsonSerializer.Serialize(detail, MutantQueriesJsonContext.Default.MutantDetail));
            }
            else
            {
                foreach (var line in MutantQueries.Describe(detail))
                {
                    Console.WriteLine(line);
                }
            }
            return ExitCodes.Completed;
        });
        return cmd;
    }

    public static Command BuildRecheckCommand()
    {
        var handles = new Argument<string[]>("handles")
        {
            Arity = ArgumentArity.OneOrMore,
            Description = "the handles of the mutants to look at again, as survivors lists them",
        };
        var run = new Option<string?>("--run")
        {
            Description = "the run they come from (default: the newest that has each)"
        };
        var wait = new Option<int?>("--wait")
        {
            Description = "wait up to this many seconds for the recheck, then report"
        };
        var json = new Option<bool>("--json") { Description = "print the run state as JSON" };
        // A recheck always runs detached: accepted so `--detach` reads as the rest of the detached commands do.
        var detach = new Option<bool>("--detach") { Hidden = true };
        var cmd = new Command("recheck",
            "After adding tests, look at the given mutants again: a detached run over the files they are in, with the "
          + "flags and scope of the run they came from. The run history reuses what nothing changed for, so it is quick. Its "
          + "status says, for each handle, its verdict before and now.")
        { handles, run, wait, json, detach };
        cmd.SetAction(async (pr, ct) =>
        {
            var repoDir = Directory.GetCurrentDirectory();
            var (started, error) = MutantQueries.Recheck(repoDir, pr.GetValue(handles) ?? [], pr.GetValue(run));
            if (started is null)
            {
                Console.Error.WriteLine($"mutato: {error}");
                return ExitCodes.NoResult;
            }

            Console.Error.WriteLine(
                $"mutato: started recheck {started.RunId} of {started.Mutants.Count} mutant(s) in {started.Files}");
            var seconds = pr.GetValue(wait) ?? 0;
            if (seconds <= 0 && pr.GetValue(json))
            {
                var runDir = RunStore.RunDir(repoDir, started.RunId);
                Print(RunStatusView.Of(runDir, RunStore.Read(runDir)!), json: true);
                return ExitCodes.Completed;
            }
            if (seconds <= 0)
            {
                Console.WriteLine(started.RunId);
                Console.Error.WriteLine($"  follow : mutato status {started.RunId} --wait 60");
                return ExitCodes.Completed;
            }

            var dir = RunStore.RunDir(repoDir, started.RunId);
            var status = await DetachedRun.WaitAsync(dir, RunStore.Read(dir)!, TimeSpan.FromSeconds(seconds), ct);
            Print(RunStatusView.Of(dir, status), pr.GetValue(json));
            return ExitCodes.Completed;
        });
        return cmd;
    }

    public static Command BuildSuperviseCommand()
    {
        var dir = new Argument<string>("run-dir");
        var cmd = new Command(DetachedRun.SuperviseCommand) { Hidden = true };
        cmd.Arguments.Add(dir);
        cmd.SetAction((pr, _) => DetachedRun.SuperviseAsync(pr.GetValue(dir)!));
        return cmd;
    }

    /// <summary>The run going in this directory, else the latest one here.</summary>
    internal static (string Dir, RunStatus Status)? Running(string repoDir)
    {
        foreach (var (dir, status) in RunStore.List(repoDir))
        {
            if (!RunPhase.IsFinal(RunStore.Live(status).Phase))
            {
                return (dir, status);
            }
        }
        return RunStore.Find(repoDir, null);
    }

    private static void Print(RunStatusView view, bool json)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(view, RunStateJsonContext.Default.RunStatusView));
            return;
        }

        foreach (var line in Describe(view, Directory.GetCurrentDirectory(), DateTimeOffset.Now))
        {
            Console.WriteLine(line);
        }
    }

    /// <summary>The run state as a person reads it.</summary>
    internal static IEnumerable<string> Describe(RunStatusView view, string cwd, DateTimeOffset now)
    {
        var r = view.Run;
        var age = now - r.StartedAt;
        yield return $"run {r.Id}: {r.Phase}  (started {r.StartedAt.LocalDateTime:yyyy-MM-dd HH:mm:ss}, "
            + $"{SweepEta.Format(age < TimeSpan.Zero ? TimeSpan.Zero : age)} ago)";
        yield return $"  scope    : {r.Scope}";
        if (r.Progress is { } p && view.Running)
        {
            var line = $"  progress : {p.Mutants:N0} mutants";
            if (r.Phase == RunPhase.Scoring)
            {
                line = $"  progress : {p.WarmDone:N0}/{p.WarmTotal:N0} warm"
                    + (p.ColdTotal > 0 ? $", cold {p.ColdDone:N0}/{p.ColdTotal:N0}" : "")
                    + (p.Suite is { } s ? $" (suite {s})" : "")
                    + (r.Eta is { } eta ? $", {eta}" : "");
            }
            yield return line;
        }
        if (r.Outcome is { } outcome)
        {
            yield return $"  outcome  : {outcome}";
        }
        if (r.Report is { } report)
        {
            yield return $"  report   : {Relative(cwd, report)}";
        }
        yield return $"  log      : {Relative(cwd, view.Log)}";
        if (view.Recheck is { Count: > 0 } recheck)
        {
            yield return $"  recheck  : {recheck.Count} mutant(s) from run {r.Recheck!.OfRun}";
            foreach (var item in recheck)
            {
                var where = item.NowWhere is { } at && at != item.Where ? $"{item.Where} (now {at})" : item.Where;
                yield return $"    {item.Handle}  {where}  {item.Was} → {item.Now}: {item.Note}";
            }
        }
        if (view.LogTail is { Count: > 0 } tail)
        {
            yield return "  end of the log:";
            foreach (var l in tail)
            {
                yield return "    " + l;
            }
        }
    }

    private static string Relative(string cwd, string path)
    {
        var rel = Path.GetRelativePath(cwd, path);
        return rel.StartsWith("..", StringComparison.Ordinal) ? path : rel;
    }
}
