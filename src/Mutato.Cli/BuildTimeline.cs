using System.Diagnostics;
using System.Text.Json;
using XenoAtom.MsBuildPipeLogger;

namespace Mutato.Cli;

/// <summary>
/// What a traced build did, as <see cref="RunTrace"/> spans. Exists only when a trace file is being
/// written. Its two sources are the ones the build already has: MSBuild's events over the pipe logger
/// for restore and each project's compile, and a small file from each compiler wrapper for what happened
/// inside it, since a wrapper is a process MSBuild starts and has no line back to this one.
/// </summary>
internal sealed class BuildTimeline
{
    /// <summary>Where a compiler wrapper leaves its timings. Set on the build process directly, because
    /// the instrumentation request also feeds the cache stamp, and tracing must not invalidate the cache.
    /// </summary>
    public const string WrapperDirVariable = "MUTATO_TRACE_BUILD_DIR";

    private readonly object gate = new();
    private readonly Dictionary<string, Stack<DateTime>> compiling = new();
    private readonly List<(string Project, DateTime Start, DateTime End)> compiles = [];
    private DateTime? restoreStart, restoreEnd;
    private string? wrapperDir;

    /// <summary>The span that what's reported here goes under.</summary>
    public Activity? Parent
    {
        get; set;
    }

    /// <summary>Whether any wrapper instrumented anything. False means the target was up to date and
    /// this run reused the instrumented assembly it found.</summary>
    public bool AnyInstrumented
    {
        get; private set;
    }

    /// <summary>Where the wrappers should write, or null when it can't be made. The wrappers' timings are
    /// optional, so a temp directory that can't be created costs them, never the build.</summary>
    public string? TryWrapperDir()
    {
        try
        {
            wrapperDir ??= Directory.CreateTempSubdirectory("mutato-trace-").FullName;
            return wrapperDir;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Attach(NamedPipeLoggerServer server)
    {
        // The time an event arrived rather than its own timestamp, whose kind doesn't survive the pipe.
        // The server drains the pipe as the build runs, so the two are close.
        server.ProjectStarted += e =>
        {
            var restore = e.TargetNames?.Contains("Restore", StringComparison.OrdinalIgnoreCase) ?? false;
            lock (gate)
            {
                if (restore)
                {
                    restoreStart ??= DateTime.UtcNow;
                }
                else if (restoreStart is not null)
                {
                    restoreEnd ??= DateTime.UtcNow;
                }
            }
        };
        server.TargetStarted += e =>
        {
            if (e.TargetName != "CoreCompile" || e.ProjectFile is not { Length: > 0 } file)
            {
                return;
            }

            lock (gate)
            {
                if (!compiling.TryGetValue(file, out var starts))
                {
                    compiling[file] = starts = new Stack<DateTime>();
                }

                starts.Push(DateTime.UtcNow);
            }
        };
        server.TargetFinished += e =>
        {
            if (e.TargetName != "CoreCompile" || e.ProjectFile is not { Length: > 0 } file)
            {
                return;
            }

            lock (gate)
            {
                if (compiling.TryGetValue(file, out var starts) && starts.TryPop(out var start))
                {
                    compiles.Add((Path.GetFileName(file), start, DateTime.UtcNow));
                }
            }
        };
    }

    /// <summary>Report one finished MSBuild process and what it did. Called once the pipe has drained,
    /// and before a failed build exits the process.</summary>
    public void BuildFinished(string project, string kind, DateTime startUtc, TimeSpan duration, int exitCode)
    {
        RunTrace.Past(RunTrace.BuildMsbuildName, Parent, startUtc, duration,
            RunTrace.Field("project", Path.GetFileName(project)),
            RunTrace.Field("kind", kind),
            RunTrace.Field("exit_code", exitCode));
        lock (gate)
        {
            if (restoreStart is { } start)
            {
                RunTrace.Past(RunTrace.BuildRestoreName, Parent, start, (restoreEnd ?? DateTime.UtcNow) - start,
                    RunTrace.Field("project", Path.GetFileName(project)));
            }

            foreach (var (name, begin, end) in compiles)
            {
                RunTrace.Past(RunTrace.BuildCompileName, Parent, begin, end - begin, RunTrace.Field("project", name));
            }

            compiles.Clear();
            compiling.Clear();
            (restoreStart, restoreEnd) = (null, null);
        }

        ReadWrapperFiles();
    }

    private void ReadWrapperFiles()
    {
        if (wrapperDir is null)
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(wrapperDir, "*.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    Report(doc.RootElement);
                }
                catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException
                    or InvalidOperationException or FormatException)
                {
                    // A wrapper that died mid-write costs its own line, never the run.
                }
            }

            Directory.Delete(wrapperDir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Temp files in a temp dir. Losing the timings is all this can cost.
        }

        wrapperDir = null;
    }

    private void Report(JsonElement sidecar)
    {
        var tags = new List<KeyValuePair<string, object?>>();
        foreach (var field in sidecar.EnumerateObject())
        {
            object? value = field.Value.ValueKind switch
            {
                JsonValueKind.Number => field.Value.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => field.Value.GetString(),
                _ => null,
            };
            if (field.Name is not ("start_utc" or "total_ms"))
            {
                tags.Add(RunTrace.Field(field.Name, value));
            }
        }

        if (sidecar.TryGetProperty("instrumented", out var instrumented) && instrumented.GetBoolean())
        {
            AnyInstrumented = true;
        }

        RunTrace.Past(RunTrace.BuildWrapperName, Parent, sidecar
            .GetProperty("start_utc")
            .GetDateTime()
            .ToUniversalTime(),
            TimeSpan.FromMilliseconds(sidecar.GetProperty("total_ms").GetDouble()), [.. tags]);
    }
}
