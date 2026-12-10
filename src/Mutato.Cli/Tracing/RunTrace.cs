using System.Diagnostics;
using System.Reflection;
using Mutato.Cli.Model;

namespace Mutato.Cli.Tracing;

/// <summary>
/// The run trace's write side: what a run did and when, as activities on one
/// <see cref="ActivitySource"/>. Off by default, and with no listener every method here returns null
/// after one check, so call sites tag through <c>?.</c> and pay nothing. See docs/TRACING.md.
/// <para>
/// <b>Orchestrator only.</b> A worker or a cold one-shot must never touch this class: those processes
/// run the suite, and TUnit and some suites register listeners of their own, which would see our
/// activities and could count them. Workers report through their existing protocol lines instead.
/// </para>
/// <para>
/// <b>Parents are explicit, and <see cref="Activity.Current"/> stays null.</b> Spans here overlap in
/// ways an ambient parent can't describe: cold runs alongside warm lanes, a worker that outlives the
/// mutants it serves and is ended from another lane's context.
/// </para>
/// </summary>
internal static class RunTrace
{
    public const string SourceName = "Mutato";
    public const string RunName = "mutato.run";
    public const string PhaseName = "mutato.phase";
    public const string WorkerName = "mutato.worker";
    public const string WarmMutantName = "mutato.warm.mutant";
    public const string WarmRunName = "mutato.warm.run";
    public const string ColdMutantName = "mutato.cold.mutant";
    public const string ColdAttemptName = "mutato.cold.attempt";
    public const string ColdAdmissionName = "mutato.cold.admission";
    public const string BuildMsbuildName = "mutato.build.msbuild";
    public const string BuildRestoreName = "mutato.build.restore";
    public const string BuildCompileName = "mutato.build.compile";
    public const string BuildWrapperName = "mutato.build.wrapper";

    /// <summary>An activity named with this prefix is a moment, not a span: the listener writes it as
    /// one line when it stops. It has to be an activity for the listener to be the only writer, and it
    /// can't be an <see cref="ActivityEvent"/>: those only reach a listener when their span stops, and a
    /// hung pass is killed before that.</summary>
    public const string EventPrefix = "mutato.event.";

    /// <summary>How many characters of free text one tag may carry. A test can dump a whole object graph
    /// into an assertion message.</summary>
    public const int MaxTagChars = 2000;

    private static readonly ActivitySource Source = new(SourceName);

    /// <summary>The clock <see cref="Activity"/> stamps every span with. It takes no <see cref="TimeProvider"/>, so a
    /// time that goes into a span beside them (<see cref="Past"/>, the trace's header) is read from this one.
    /// </summary>
    public static TimeProvider SpanClock => TimeProvider.System;

    /// <summary>Where the compiler wrappers leave their timings, and whether to attach the build logger.
    /// Null unless a trace file is being written, so a run that only asked for the verdict log builds
    /// exactly as an untraced one does.</summary>
    public static BuildTimeline? Build
    {
        get; internal set;
    }

    private static Activity? Start(string name, Activity? parent, params KeyValuePair<string, object?>[] tags)
    {
        var current = Activity.Current;
        var span = Source.StartActivity(name, ActivityKind.Internal, parent?.Context ?? default, tags);
        Activity.Current = current;
        return span;
    }

    private static KeyValuePair<string, object?> Tag(string key, object? value) => new(key, value);

    /// <summary>A span that already happened, from timings something else measured.</summary>
    public static void Past(string name, Activity? parent, DateTime startUtc, TimeSpan duration,
        params KeyValuePair<string, object?>[] tags)
    {
        if (!Source.HasListeners())
        {
            return;
        }

        var current = Activity.Current;
        var span = Source.StartActivity(name, ActivityKind.Internal, parent?.Context ?? default, tags, null,
            new DateTimeOffset(DateTime.SpecifyKind(startUtc, DateTimeKind.Utc)));
        Activity.Current = current;
        if (span is not null)
        {
            span.SetEndTime(span.StartTimeUtc + duration);
            span.Stop();
        }
    }

    public static KeyValuePair<string, object?> Field(string key, object? value) => new(key, value);

    /// <summary>A moment under <paramref name="parent"/>.</summary>
    public static void Event(Activity? parent, string name, params KeyValuePair<string, object?>[] tags)
    {
        if (parent is not null)
        {
            Start(EventPrefix + name, parent, tags)?.Stop();
        }
    }

    public static Activity? Run(string? requestedHost, int lanes, int coldSlots, int timeoutSec, string? filter)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        var assembly = typeof(RunTrace).Assembly;
        return Start(RunName, null,
            Tag("version", assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString()),
            Tag("requested_host", requestedHost ?? "auto"),
            Tag("lanes", lanes),
            Tag("cold_slots", coldSlots),
            Tag("timeout_s", timeoutSec),
            Tag("filter", filter));
    }

    public static Activity? Phase(Activity? run, string phase, string? host = null, int? attempt = null)
    {
        if (run is null)
        {
            return null;
        }

        return Start(PhaseName, run, Tag("phase", phase), Tag("host", host), Tag("attempt", attempt));
    }

    public static void HostFallback(Activity? run, string from, string to, string stage, string? reason)
    {
        Event(run, "host.fallback", Tag("from", from), Tag("to", to), Tag("stage", stage), Tag("reason", reason));
    }

    public static Activity? Worker(Activity? parent, int id, string reason, int? activeMutant, string? host)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        return Start(WorkerName, parent, Tag("worker", id), Tag("reason", reason), Tag("active_mutant", activeMutant),
            Tag("requested_host", host));
    }

    public static Activity? WarmMutant(Activity? phase, Mutant m, int lane, string sweep, int budgetMs, int inactivityMs,
        int envelopeCeiling, int tests, double predictedMs)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        return Start(WarmMutantName, phase,
            Tag("id", m.Id),
            Tag("sweep", sweep),
            Tag("lane", lane),
            Tag("budget_ms", budgetMs),
            Tag("inactivity_ms", inactivityMs),
            Tag("envelope", envelopeCeiling),
            Tag("tests", tests),
            Tag("predicted_ms", Math.Round(predictedMs, 1)),
            Tag("op", m.Operator),
            Tag("location", m.Location),
            Tag("symbol", m.Symbol));
    }

    /// <summary>The verdict a warm reading led to. <paramref name="decision"/> is the path that decided
    /// it; the verdict log's <c>kind</c> column.</summary>
    public static void WarmVerdict(Activity? span, MutantStatus status, string decision, int passed, int failed,
        long elapsedMs, string path, bool requeued)
    {
        if (span is null)
        {
            return;
        }

        span.SetTag("status", status.ToString());
        span.SetTag("decision", decision);
        span.SetTag("passed", passed);
        span.SetTag("failed", failed);
        span.SetTag("elapsed_ms", elapsedMs);
        span.SetTag("path", path);
        span.SetTag("requeued", requeued);
        span.Stop();
    }

    /// <summary>One RUN command. A mutant can have several, and <c>seq</c> counts them per worker
    /// because those readings are what show a worker going bad.</summary>
    public static Activity? WarmRun(Activity? parent, int mutantId, int lane, ITracedWorker worker)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        var span = Start(WarmRunName, parent, Tag("id", mutantId), Tag("lane", lane), Tag("worker", worker.TraceId),
            Tag("seq", worker.NextRunSequence()));
        return span;
    }

    public static void EndWarmRun(Activity? span, RunResult? result)
    {
        if (span is null)
        {
            return;
        }

        if (result is { } r)
        {
            span.SetTag("passed", r.Passed);
            span.SetTag("failed", r.Failed);
            span.SetTag("skipped", r.Skipped > 0 ? r.Skipped : null);
            span.SetTag("cancelled", r.Cancelled);
            span.SetTag("carried_from", r.CarriedFrom > 0 ? r.CarriedFrom : null);
            span.SetTag("killed_by", r.KilledBy);
            span.SetTag("detail", r.Detail);
            span.SetTag("message_hash", r.MessageHash);
            span.SetTag("run_ms", r.RunMs);
            span.SetTag("test_ms", r.TestMs);
            span.SetTag("reach", r.Reach.Field);
            if (r.CleanReplay is { } replay)
            {
                span.SetTag("replay_passed", replay.Passed);
                span.SetTag("replay_ms", replay.Ms);
            }
        }
        else
        {
            span.SetTag("no_reply", true);
        }

        span.Stop();
    }

    public static Activity? ColdMutant(Activity? phase, Mutant m, Func<Mutant, string> route)
    {
        if (phase is null)
        {
            return null;
        }

        return Start(ColdMutantName, phase, Tag("id", m.Id), Tag("route", route(m)), Tag("op", m.Operator),
            Tag("location", m.Location));
    }

    public static Activity? ColdAdmission(Activity? mutant) => mutant is null ? null : Start(ColdAdmissionName, mutant);

    /// <summary>How long a cold run waited to be admitted: for a slot, its turn, room on the CPU and in memory.
    /// </summary>
    public static void EndColdAdmission(Activity? span, TimeSpan slot, TimeSpan turn, TimeSpan cpu, TimeSpan memory)
    {
        if (span is null)
        {
            return;
        }

        span.SetTag("slot_ms", slot.TotalMilliseconds);
        span.SetTag("turn_ms", turn.TotalMilliseconds);
        span.SetTag("cpu_ms", cpu.TotalMilliseconds);
        span.SetTag("memory_ms", memory.TotalMilliseconds);
        span.SetTag("limited_by", LimitedBy(slot, turn, cpu, memory));
        span.Stop();
    }

    /// <summary>Whichever held a cold run up most, counting the wait for a slot before admission.</summary>
    public static string LimitedBy(TimeSpan slot, TimeSpan turn, TimeSpan cpu, TimeSpan memory)
    {
        var worst = new[] { (slot, "slot"), (turn, "turn"), (cpu, "cpu"), (memory, "memory") }.MaxBy(w => w.Item1);
        return worst.Item1 >= TimeSpan.FromMilliseconds(1) ? worst.Item2 : "none";
    }

    public static Activity? ColdAttempt(Activity? mutant, int id, bool failFast, bool viaWorker) =>
        mutant is null
            ? null
            : Start(ColdAttemptName, mutant, Tag("id", id), Tag("fail_fast", failFast),
                Tag("runner", viaWorker ? "worker" : "bare-exec"));

    /// <summary>How one cold attempt ended. <paramref name="printed"/> is what a bare exec's output says, the only
    /// account of itself it gives; a cold worker reports on stderr instead.</summary>
    public static void EndColdAttempt(Activity span, MutantStatus status, bool hardKilled, int? exitCode, bool aborting,
        (int Passed, int Failed)? workerCount, string? killedBy, string? detail, string? stallLine,
        PrintedTests? printed)
    {
        span.SetTag("status", status.ToString());
        span.SetTag("exit_code", exitCode);
        span.SetTag("exit_reason", (hardKilled, aborting, exitCode) switch
        {
            (true, true, _) or (false, true, not 0) => "aborted",
            (true, _, _) => "hard-kill",
            (_, _, ColdVerdict.Survived) => "green",
            (_, _, ColdVerdict.TestFailed) => "test-failed",
            (_, _, ColdVerdict.Stalled) => "stalled",
            (_, _, ColdVerdict.Incomplete) => "deadline",
            _ => $"exit-{exitCode}",
        });
        span.SetTag("killed_by", killedBy);
        span.SetTag("detail", detail);
        span.SetTag("stall", stallLine);
        TagTestsRun(span, workerCount, printed);
        span.Stop();
    }

    private static void TagTestsRun(Activity span, (int Passed, int Failed)? workerCount, PrintedTests? printed)
    {
        if (workerCount is { } count)
        {
            span.SetTag("tests_run", count.Passed + count.Failed);
            span.SetTag("tests_passed", count.Passed);
            span.SetTag("tests_failed", count.Failed);
            span.SetTag("tests_source", "worker");
            return;
        }

        if (printed is not { } output)
        {
            span.SetTag("tests_missing", "the process never said how far it got");
            return;
        }

        if (output.Unreadable is { } unreadable)
        {
            span.SetTag("tests_missing", unreadable);
            return;
        }

        span.SetTag("killed_by", output.FirstFailed);
        span.SetTag("stopped_by_fail_fast", output.StoppedByFailFast);
        span.SetTag("last_active", output.LastActive);
        if (output.Executed is { } executed)
        {
            span.SetTag("tests_run", executed);
            span.SetTag("tests_passed", output.Succeeded);
            span.SetTag("tests_failed", output.Failed);
            span.SetTag("tests_source", "stdout");
        }
        else
        {
            span.SetTag("tests_missing", output.StoppedByFailFast
                ? "fail-fast ended the run before a summary"
                : "no summary in the output");
        }
    }

    /// <summary>What a bare exec's stdout says about the tests it ran, as the trace tags it: the counts, or
    /// <paramref name="Unreadable"/>, why the output couldn't be read.</summary>
    public readonly record struct PrintedTests(int? Executed, int? Succeeded, int? Failed, string? FirstFailed,
        bool StoppedByFailFast, string? LastActive, string? Unreadable = null);

    /// <summary>What a coverage pass went through, and how it ended, for naming a hang. Fed each
    /// line the reader saw on its way to the reply, and adds no reader or timer of its own.</summary>
    public sealed class SuitePassObserver(Activity phase, TimeProvider time)
    {
        private const long ProgressEveryMs = 5000;

        private long lastProgressAt = Clock.NowMs(time);
        private long lastProgressEventAt = Clock.NowMs(time) - ProgressEveryMs;
        private int lastDone;
        private string? lastHeartbeat;

        public void Line(string line)
        {
            if (line.StartsWith("PRG ", StringComparison.Ordinal) && int.TryParse(line.AsSpan(4), out var done))
            {
                var now = Clock.NowMs(time);
                lastProgressAt = now;
                lastDone = done;
                if (now - lastProgressEventAt >= ProgressEveryMs)
                {
                    lastProgressEventAt = now;
                    Event(phase, "progress", Tag("done", done));
                }
            }
            else if (RunningNotice.Parse(line) is { } running)
            {
                Event(phase, "running", Tag("total", running.Total), Tag("names", string.Join("\n", running.Names)));
            }
            else if (line.Contains("active:", StringComparison.Ordinal))
            {
                // Not a protocol line: the test framework writes it to this pipe while a test hangs on MTP.
                lastHeartbeat = line;
                Event(phase, "heartbeat", Tag("line", line));
            }
        }

        /// <summary>Close the pass's phase: how it ended, and each failure it wrote to its sidecar.</summary>
        public void Finish<T>(SuitePassEnd<T> end, TimeSpan silence, int? passed, int? failed, string failFile, string? host,
            int attempt) where T : struct
        {
            var pass = phase.GetTagItem("phase") as string;
            phase.SetTag("host", host);
            phase.SetTag("passed", passed);
            phase.SetTag("failed", failed);
            BaselineFailures(phase, failFile, host, pass, attempt);
            phase.SetTag("hung", end.Hung);
            phase.SetTag("crashed", end.Reply is null && !end.Hung);
            phase.SetTag("silence_limit_ms", silence.TotalMilliseconds);
            phase.SetTag("last_progress_done", lastDone);
            phase.SetTag("since_last_progress_ms", Clock.NowMs(time) - lastProgressAt);
            phase.SetTag("last_heartbeat", lastHeartbeat);
            if (end.Running is { } r)
            {
                phase.SetTag("still_running_total", r.Total);
                phase.SetTag("still_running", string.Join("\n", r.Names));
            }

            phase.Stop();
        }
    }

    public static SuitePassObserver? ObservePass(Activity? phase, TimeProvider time) => phase is null
        ? null
        : new SuitePassObserver(phase, time);

    /// <summary>The failures a pass wrote to its sidecar, which holds at most
    /// <see cref="RunSink.MaxFailures"/>. Only read when tracing: an untraced run reads the file only
    /// to print the first few.</summary>
    public static void BaselineFailures(Activity? phase, string failFile, string? host, string? pass, int attempt)
    {
        if (phase is null || !File.Exists(failFile))
        {
            return;
        }

        try
        {
            foreach (var line in File.ReadLines(failFile))
            {
                Event(phase, "baseline.failure", Tag("test", FailedTestIn(line)), Tag("failure", line),
                    Tag("host", host), Tag("pass", pass), Tag("attempt", attempt));
            }
        }
        catch (IOException)
        {
            // A diagnostic: a sidecar that can't be read costs these lines, never the run.
        }
    }

    /// <summary>The test a failure line names: hosts write "name — detail", the direct host "id: detail".</summary>
    internal static string? FailedTestIn(string failure)
    {
        var dash = failure.IndexOf(" — ", StringComparison.Ordinal);
        if (dash > 0)
        {
            return failure[..dash];
        }

        var colon = failure.IndexOf(": ", StringComparison.Ordinal);
        return colon > 0 ? failure[..colon] : null;
    }
}
