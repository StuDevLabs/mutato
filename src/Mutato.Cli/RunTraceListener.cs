using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Mutato.Cli;

/// <summary>
/// Turns <see cref="RunTrace"/>'s activities into files: the JSON-lines trace
/// (<c>MUTATO_TRACE=&lt;file&gt;</c>) and the older verdict log (<c>MUTATO_VERDICT_LOG=&lt;file&gt;</c>),
/// which is now derived from the same activities. With neither set nothing listens, and every
/// activity call in the run stops at its first check.
/// <para>
/// A span is written twice, on start and on stop, with each line flushed as it's written. A hung pass
/// can be killed at any moment, and the spans it leaves open are the evidence: a start line with no stop
/// says it was in flight. Writing is synchronous under one lock so lines can't interleave; it happens at
/// most a few times per mutant, in this process and never in a test process.
/// </para>
/// <para>
/// A trace never fails a run: the first write error turns the sink off and says so once.
/// </para>
/// </summary>
internal sealed class RunTraceListener : IDisposable
{
    public const string TraceVariable = "MUTATO_TRACE";
    public const string VerdictLogVariable = "MUTATO_VERDICT_LOG";
    public const int SchemaVersion = 1;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        // Test names and messages stay readable, and the file is never embedded in HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        SkipValidation = true,
    };

    private readonly ActivityListener listener;
    private readonly object gate = new();
    private readonly Stream? trace;
    private readonly TextWriter? verdictLog;
    private readonly TextWriter errors;
    private readonly ArrayBufferWriter<byte> buffer = new(1024);
    private readonly Utf8JsonWriter writer;
    private readonly DateTime startedUtc = DateTime.UtcNow;
    private bool traceBroken;

    /// <param name="trace">The JSON-lines sink, or null to write none.</param>
    /// <param name="verdictLog">The verdict log, or null to write none.</param>
    /// <param name="errors">Where a failing sink says so, once.</param>
    public RunTraceListener(Stream? trace, TextWriter? verdictLog, TextWriter errors)
    {
        this.trace = trace;
        this.verdictLog = verdictLog;
        this.errors = errors;
        writer = new Utf8JsonWriter(buffer, WriterOptions);
        WriteHeader();
        listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == RunTrace.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                Keeps(trace is not null, options.Name)
                    ? ActivitySamplingResult.AllDataAndRecorded
                    : ActivitySamplingResult.None,
            ActivityStarted = Started,
            ActivityStopped = Stopped,
        };
        ActivitySource.AddActivityListener(listener);
    }

    /// <summary>A run that only wants the verdict log keeps only what that log reads.</summary>
    internal static bool Keeps(bool tracing, string activityName) => tracing || activityName == RunTrace.WarmMutantName;

    /// <summary>The listener the environment asks for, or null when it asks for none.</summary>
    public static RunTraceListener? FromEnvironment()
    {
        var tracePath = Environment.GetEnvironmentVariable(TraceVariable);
        var verdictPath = Environment.GetEnvironmentVariable(VerdictLogVariable);
        var trace = tracePath is { Length: > 0 }
            ? Open(tracePath, TraceVariable, p => new FileStream(p, FileMode.Create, FileAccess.Write, FileShare.Read))
            : null;
        var verdicts = verdictPath is { Length: > 0 }
            ? Open(verdictPath, VerdictLogVariable, p => new StreamWriter(p, append: true) { AutoFlush = true })
            : null;
        if (trace is null && verdicts is null)
        {
            return null;
        }

        if (trace is not null)
        {
            RunTrace.Build = new BuildTimeline();
        }

        return new RunTraceListener(trace, verdicts, Console.Error);
    }

    private static T? Open<T>(string path, string variable, Func<string, T> open) where T : class
    {
        try
        {
            return open(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            Console.Error.WriteLine($"  ! {variable}: can't write {path} ({e.Message}); carrying on without it");
            return null;
        }
    }

    private void WriteHeader()
    {
        if (trace is null)
        {
            return;
        }

        lock (gate)
        {
            WriteLine(w =>
            {
                w.WriteString("ev", "trace");
                w.WriteNumber("schema", SchemaVersion);
                w.WriteString("t", startedUtc);
                w.WriteNumber("pid", Environment.ProcessId);
            });
        }
    }

    private void Started(Activity activity)
    {
        if (trace is null || IsEvent(activity))
        {
            return;
        }

        lock (gate)
        {
            WriteLine(w =>
            {
                w.WriteString("ev", "start");
                w.WriteNumber("ms", Since(activity.StartTimeUtc));
                w.WriteString("name", activity.OperationName);
                w.WriteString("span", activity.SpanId.ToString());
                WriteParent(w, activity);
                WriteTags(w, activity);
            });
        }
    }

    private void Stopped(Activity activity)
    {
        if (activity.OperationName == RunTrace.WarmMutantName)
        {
            WriteVerdictRow(activity);
        }

        if (trace is null)
        {
            return;
        }

        var end = activity.StartTimeUtc + activity.Duration;
        lock (gate)
        {
            WriteLine(w =>
            {
                if (IsEvent(activity))
                {
                    w.WriteString("ev", "point");
                    w.WriteNumber("ms", Since(end));
                    w.WriteString("name", activity.OperationName[RunTrace.EventPrefix.Length..]);
                    WriteParent(w, activity);
                }
                else
                {
                    w.WriteString("ev", "stop");
                    w.WriteNumber("ms", Since(end));
                    w.WriteString("span", activity.SpanId.ToString());
                    w.WriteNumber("dur_ms", Math.Round(activity.Duration.TotalMilliseconds, 3));
                }

                WriteTags(w, activity);
            });
        }
    }

    private static bool IsEvent(Activity activity) =>
        activity.OperationName.StartsWith(RunTrace.EventPrefix, StringComparison.Ordinal);

    private double Since(DateTime utc) => Math.Round((utc - startedUtc).TotalMilliseconds, 3);

    private static void WriteParent(Utf8JsonWriter w, Activity activity)
    {
        if (activity.ParentSpanId != default)
        {
            w.WriteString("parent", activity.ParentSpanId.ToString());
        }
    }

    private static void WriteTags(Utf8JsonWriter w, Activity activity)
    {
        w.WriteStartObject("tags");
        foreach (var (key, value) in activity.TagObjects)
        {
            switch (value)
            {
                case null:
                    break;
                case string s:
                    w.WriteString(key, Printable(s));
                    break;
                case bool b:
                    w.WriteBoolean(key, b);
                    break;
                case int i:
                    w.WriteNumber(key, i);
                    break;
                case long l:
                    w.WriteNumber(key, l);
                    break;
                case double d:
                    w.WriteNumber(key, Math.Round(d, 3));
                    break;
                default:
                    w.WriteString(key, Printable(value.ToString() ?? ""));
                    break;
            }
        }

        w.WriteEndObject();
    }

    /// <summary>Capped, and valid text. A failure message can hold anything a mutant made of a string,
    /// and the JSON writer refuses a lone surrogate.</summary>
    private static string Printable(string s)
    {
        if (s.Length > RunTrace.MaxTagChars)
        {
            s = s[..RunTrace.MaxTagChars] + "…";
        }

        foreach (var c in s)
        {
            if (char.IsSurrogate(c))
            {
                return Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(s));
            }
        }

        return s;
    }

    private void WriteLine(Action<Utf8JsonWriter> body)
    {
        if (traceBroken || trace is null)
        {
            return;
        }

        try
        {
            buffer.Clear();
            writer.Reset();
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
            writer.Flush();
            trace.Write(buffer.WrittenSpan);
            trace.WriteByte((byte)'\n');
            // To the OS, not the disk: what a SIGKILL must not lose is what's in this process.
            trace.Flush();
        }
        catch (Exception e)
        {
            traceBroken = true;
            errors.WriteLine($"  ! {TraceVariable}: stopped writing the trace ({e.Message}); the run carries on");
        }
    }

    /// <summary>Today's row, rebuilt from the mutant's tags. One span holds at most one row: a span
    /// without a decision is a mutant the run gave up on, which never had a row.</summary>
    private void WriteVerdictRow(Activity m)
    {
        if (verdictLog is null || m.GetTagItem("decision") is null)
        {
            return;
        }

        var prefix = m.GetTagItem("sweep") switch
        {
            SweepTags.Audit => "audit:",
            SweepTags.Snapshot => "snapshot:",
            _ => "",
        };
        lock (gate)
        {
            try
            {
                verdictLog.WriteLine(
                    $"{m.GetTagItem("id")}|{m.GetTagItem("status")}|{prefix}{m.GetTagItem("decision")}"
                    + $"|{m.GetTagItem("passed")}|{m.GetTagItem("failed")}|{m.GetTagItem("op")}"
                    + $"|{m.GetTagItem("location")}|{m.GetTagItem("symbol")}|{m.GetTagItem("envelope")}"
                    + $"|{m.GetTagItem("budget_ms")}|{m.GetTagItem("elapsed_ms")}");
            }
            catch (Exception)
            {
                // As before: a diagnostic log that can't be written doesn't stop a run.
            }
        }
    }

    public void Dispose()
    {
        listener.Dispose();
        RunTrace.Build = null;
        lock (gate)
        {
            traceBroken = true;
            // Each on its own: a full disk fails the last flush here too, after the report is written,
            // and that must not turn a finished run into a failed one.
            Quietly(() => trace?.Dispose());
            Quietly(() => verdictLog?.Dispose());
            Quietly(writer.Dispose);
        }
    }

    private static void Quietly(Action dispose)
    {
        try
        {
            dispose();
        }
        catch (Exception)
        {
            // The sink already said so if it had anything to say.
        }
    }
}

/// <summary>The <c>sweep</c> tag on a warm mutant.</summary>
internal static class SweepTags
{
    public const string Scoring = "scoring";
    public const string Audit = "audit";
    public const string Snapshot = "snapshot";
}

/// <summary>
/// What a bare-exec cold run's stdout says about itself. Mutato's own cold workers report this on
/// stderr, but a bare exec is the test app's own runner: this reads what it happens to print, and every
/// field is null when it didn't. A run stopped by <c>--fail-fast</c> or killed prints no summary.
/// </summary>
internal sealed record ColdOutput(int? Total, int? Failed, int? Succeeded, int? Skipped, string? FirstFailed,
    bool StoppedByFailFast, string? LastActive)
{
    /// <summary>Tests that ran, the same count a cold worker reports: passed plus failed, without skipped.
    /// </summary>
    public int? Executed => Total - (Skipped ?? 0);

    private const string SummaryMarker = "Test run summary:";
    private const string FailFastMarker = "Test execution stopped due to fail-fast";

    public static ColdOutput Parse(string stdout)
    {
        int? total = null, failed = null, succeeded = null, skipped = null;
        string? firstFailed = null, lastActive = null;
        var stopped = false;
        var inSummary = false;
        foreach (var raw in stdout.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (line.StartsWith(SummaryMarker))
            {
                inSummary = true;
            }
            else if (line.StartsWith(FailFastMarker))
            {
                stopped = true;
            }
            else if (inSummary && Count(line, "total:") is { } t)
            {
                total = t;
            }
            else if (inSummary && Count(line, "failed:") is { } f)
            {
                failed = f;
            }
            else if (inSummary && Count(line, "succeeded:") is { } s)
            {
                succeeded = s;
            }
            else if (inSummary && Count(line, "skipped:") is { } k)
            {
                skipped = k;
            }
            else if (firstFailed is null && raw.StartsWith("failed ") && line.Length > "failed ".Length)
            {
                firstFailed = FailedName(line);
            }
            else if (line.Contains("active:", StringComparison.Ordinal))
            {
                lastActive = line.ToString();
            }
        }

        return new ColdOutput(total, failed, succeeded, skipped, firstFailed, stopped, lastActive);
    }

    private static int? Count(ReadOnlySpan<char> line, string field) =>
        line.StartsWith(field) && int.TryParse(line[field.Length..].Trim(), out var n) ? n : null;

    /// <summary>"failed Some_Test (12ms)" -> Some_Test.</summary>
    private static string FailedName(ReadOnlySpan<char> line)
    {
        var name = line["failed ".Length..];
        var paren = name.LastIndexOf(" (");
        return (paren > 0 ? name[..paren] : name).ToString();
    }
}
