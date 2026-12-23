using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Setup;

namespace Mutato.Cli.Records;

/// <summary>Where a detached run is. The run moves through these in order and ends on one of the last three.
/// </summary>
internal static class RunPhase
{
    /// <summary>Written by <c>mutato run --detach</c> before the run's own process has started.</summary>
    public const string Starting = "starting";
    /// <summary>Reading the config, finding the targets and suites.</summary>
    public const string Setup = "setup";
    /// <summary>Building the suites with the targets instrumented (one step in mutato), then precompiling.</summary>
    public const string Build = "build";
    /// <summary>The coverage pass: the unmutated suite run that records each test's baseline and what it covers, and
    /// the second unmutated pass after it.</summary>
    public const string Baseline = "baseline";
    /// <summary>The sweep: each mutant scored against its covering tests.</summary>
    public const string Scoring = "scoring";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static bool IsFinal(string phase) => phase is Done or Failed or Cancelled;
}

/// <summary>A sweep's progress as the heartbeat counts it: for a run with several suites (ADR 0002), the suite now
/// sweeping, and each suite's sweep counts from zero.</summary>
internal sealed record RunProgress
{
    public int Mutants
    {
        get; init;
    }
    public int WarmDone
    {
        get; init;
    }
    public int WarmTotal
    {
        get; init;
    }
    public int ColdDone
    {
        get; init;
    }
    public int ColdTotal
    {
        get; init;
    }
    /// <summary>"2/3 Foo.Tests" while a run with several suites sweeps one of them; null with one suite.</summary>
    public string? Suite
    {
        get; init;
    }
}

/// <summary>
/// A detached run's <c>status.json</c>: the run state every surface reads, CLI and MCP alike. Written by the
/// run's own processes only, always whole (a temp file, then a rename), so a reader never sees half of one.
/// </summary>
internal sealed record RunStatus
{
    public required string Id
    {
        get; init;
    }
    public required string Phase
    {
        get; init;
    }
    /// <summary>The repo directory the run works in: its <c>.mutato/</c> holds the run's folder.</summary>
    public required string Directory
    {
        get; init;
    }
    /// <summary>What the run mutates, in words.</summary>
    public required string Scope
    {
        get; init;
    }
    /// <summary>The mutate flags the run was started with, as its process receives them.</summary>
    public required IReadOnlyList<string> Args
    {
        get; init;
    }
    public required DateTimeOffset StartedAt
    {
        get; init;
    }
    public DateTimeOffset UpdatedAt
    {
        get; init;
    }
    public DateTimeOffset? FinishedAt
    {
        get; init;
    }
    /// <summary>The run's supervisor: its own process group, so a cancel reaches every process the run started.</summary>
    public int? Pid
    {
        get; init;
    }
    /// <summary>When <see cref="Pid"/> started, so a recycled pid isn't taken for the run.</summary>
    public DateTimeOffset? PidStartedAt
    {
        get; init;
    }
    public RunProgress? Progress
    {
        get; init;
    }
    /// <summary>The sweep's time-left estimate, in words ("~12m left").</summary>
    public string? Eta
    {
        get; init;
    }
    /// <summary>The end-of-run totals, from the run's summary: the same shape as <see cref="RunResults.Totals"/>.
    /// </summary>
    public ResultTotals? Totals
    {
        get; init;
    }
    /// <summary>What a <c>--since</c> run was compared with, which <see cref="Totals"/> is limited to; null for any
    /// other run, and until the run knows its totals or that it has nothing to mutate.</summary>
    public DiffScope? Diff
    {
        get; init;
    }
    /// <summary>What the summary says beside the score when the run passed its break only by the mutant a diff is
    /// excused (<see cref="Presentation.RunSummary.BreakExcused"/>); null otherwise.</summary>
    public string? BreakExcused
    {
        get; init;
    }
    /// <summary>What went wrong before the sweep, when the run said: <see cref="RunProblem"/>.</summary>
    public string? Problem
    {
        get; init;
    }
    /// <summary>The selectors that named nothing, with what each might have meant, when the run stopped for them
    /// (<see cref="RunProblem.SelectorMiss"/>).</summary>
    public string? SelectorMiss
    {
        get; init;
    }
    /// <summary>The run is past checking its selectors: a miss would have stopped it by now.</summary>
    public bool SelectorsChecked
    {
        get; init;
    }
    /// <summary>The <c>--files</c> the run went by, from its flags or its config, as it read them when it checked its
    /// selectors: what a recheck of it replays.</summary>
    public string? Files
    {
        get; init;
    }
    /// <summary>Why the run ended with nothing to mutate, when it did: "no .cs or .fs changes since main
    /// (merge-base 1a2b3c4d5e6f)". The outcome carries it, since the log is the only other place that says.</summary>
    public string? NothingToMutate
    {
        get; init;
    }
    public int? ExitCode
    {
        get; init;
    }
    /// <summary>The outcome in words, once the run has ended: what the exit code means and what to do about it.</summary>
    public string? Outcome
    {
        get; init;
    }
    /// <summary>The HTML report, once written.</summary>
    public string? Report
    {
        get; init;
    }
    /// <summary>Set by <c>mutato cancel</c>'s signal, so an exit it caused reads as cancelled.</summary>
    public bool CancelRequested
    {
        get; init;
    }
    /// <summary>For a recheck: the mutants it was started to look at again, and how the earlier run saw them.</summary>
    public RecheckTarget? Recheck
    {
        get; init;
    }
}

/// <summary>What a recheck run was started for: mutants by handle, from an earlier run.</summary>
internal sealed record RecheckTarget
{
    public required string OfRun
    {
        get; init;
    }
    public required IReadOnlyList<RecheckedMutant> Mutants
    {
        get; init;
    }
    /// <summary>What the recheck found for each, as it was when the recheck ended: kept, so a later edit to the source
    /// doesn't turn an ended recheck's outOfScope into gone. Null while it runs.</summary>
    public IReadOnlyList<RecheckItem>? Found
    {
        get; init;
    }
}

internal sealed record RecheckedMutant
{
    public required string Handle
    {
        get; init;
    }
    public required string Where
    {
        get; init;
    }
    /// <summary>Its verdict in <see cref="RecheckTarget.OfRun"/>.</summary>
    public required string Was
    {
        get; init;
    }
    /// <summary>Its span and text as that run saw them, kept here so the recheck can tell whether its code changed
    /// even once that run's folder has been pruned. Null in an older status.</summary>
    public RecheckedSpan? Span
    {
        get; init;
    }
}

/// <summary>Where a rechecked mutant was, and the text there (the file relative to the repo). <see cref="Lines"/> is
/// the whole of the lines its span covers as the recheck started, as its handle's key reads them; null when they no
/// longer held the mutant then.</summary>
internal sealed record RecheckedSpan(string File, int Line, int Column, int EndLine, int EndColumn, string Original,
    string? Lines = null);

/// <summary>What went wrong before any mutant was scored, as the run saw it: refines a "no result" exit's words.
/// </summary>
internal static class RunProblem
{
    public const string BaselineRed = "baseline-red";
    public const string BaselineEmpty = "baseline-empty";
    /// <summary>A green baseline that reached no mutant.</summary>
    public const string BaselineReachedNothing = "baseline-reached-nothing";
    public const string Refused = "refused";
    /// <summary>A <c>--filter</c> or <c>--files</c> entry named nothing in the run's code (ADR 0005).</summary>
    public const string SelectorMiss = "selector-miss";
}

/// <summary>Who holds the one-run-per-clone lock: written beside it by the holder.</summary>
internal sealed record RunLockInfo
{
    public required string Id
    {
        get; init;
    }
    public required string RunDir
    {
        get; init;
    }
    public int Pid
    {
        get; init;
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RunStatus))]
[JsonSerializable(typeof(RunLockInfo))]
[JsonSerializable(typeof(RunStatusView))]
internal sealed partial class RunStateJsonContext : JsonSerializerContext;

/// <summary>
/// The on-disk layout of detached runs: <c>.mutato/runs/&lt;id&gt;/</c> under the repo directory, holding
/// <c>status.json</c>, <c>run.log</c> and the reports. Runs left by an earlier session are found by scanning the
/// folder; nothing else indexes them.
/// </summary>
internal static class RunStore
{
    public const string RunsDirName = "runs";
    public const string StatusFileName = "status.json";
    public const string LogFileName = "run.log";
    public const string HtmlReportName = "mutation-report.html";

    /// <summary>How many ended runs a new run leaves in place; older ones are deleted when it starts.</summary>
    public const int KeepEnded = 20;

    public static string RunsDir(string repoDir) => Path.Combine(repoDir, MutatoDir.Name, RunsDirName);

    public static string RunDir(string repoDir, string id) => Path.Combine(RunsDir(repoDir), id);

    public static string StatusPath(string runDir) => Path.Combine(runDir, StatusFileName);

    public static string LogPath(string runDir) => Path.Combine(runDir, LogFileName);

    /// <summary>A new run id: sortable by start time, unique enough for one clone (<c>20261127-142501-3fa9</c>).</summary>
    public static string NewId(DateTimeOffset now) =>
        $"{now.UtcDateTime:yyyyMMdd-HHmmss}-{Random.Shared.Next(0x10000):x4}";

    /// <summary>True for a string that can name a run's folder: no separators, no dots to climb out with.</summary>
    public static bool IsValidId(string id) =>
        id.Length is > 0 and < 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Creates the run's folder. <c>.mutato/</c> is made the way a report write makes it (self-hiding when new),
    /// and <c>runs/</c> hides itself from git too, so a repo whose committed <c>.gitignore</c> predates runs keeps them
    /// out of commits.</summary>
    public static string Create(string repoDir, string id)
    {
        MutatoDir.EnsureCreated(repoDir);
        var runs = RunsDir(repoDir);
        Directory.CreateDirectory(runs);
        var ignore = Path.Combine(runs, ".gitignore");
        if (!File.Exists(ignore))
        {
            File.WriteAllText(ignore, MutatoDir.SelfHidingRunsGitIgnore);
        }
        var dir = RunDir(repoDir, id);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>A new run's folder, reserved by creating its first status: two starts in the same second that draw the
    /// same id can't share a folder, as the second draws again.</summary>
    public static (string Id, string Dir) Reserve(string repoDir, DateTimeOffset now, Func<string, RunStatus> initial)
    {
        while (true)
        {
            var id = NewId(now);
            var dir = Create(repoDir, id);
            FileStream fs;
            try
            {
                fs = new FileStream(StatusPath(dir), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (IOException) when (File.Exists(StatusPath(dir)))
            {
                // Another start holds this id.
                continue;
            }

            // Ours from here: a failure to write it is a storage error, reported, not a collision to retry past.
            try
            {
                using (fs)
                {
                    JsonSerializer.Serialize(fs, initial(id) with { UpdatedAt = now },
                        RunStateJsonContext.Default.RunStatus);
                }
                return (id, dir);
            }
            catch
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }
    }

    /// <summary>Where a cancel is written down, apart from the status: the run writes its status, and two writers
    /// would lose one's update.</summary>
    public static string CancelPath(string runDir) => Path.Combine(runDir, "cancel-requested");

    public static void RequestCancel(string runDir, TimeProvider time) =>
        File.WriteAllText(CancelPath(runDir), time.GetLocalNow().ToString("O") + Environment.NewLine);

    public static bool CancelRequested(string runDir) => File.Exists(CancelPath(runDir));

    public static void Write(string runDir, RunStatus status, TimeProvider time)
    {
        var stamped = status with { UpdatedAt = time.GetLocalNow() };
        AtomicFile.WriteAllText(
            StatusPath(runDir),
            JsonSerializer.Serialize(stamped, RunStateJsonContext.Default.RunStatus));
    }

    /// <summary>The status as written, or null when the run has none (yet) or it can't be read.</summary>
    public static RunStatus? Read(string runDir)
    {
        var path = StatusPath(runDir);
        // A rename on Windows can briefly refuse a reader; a few tries ride over it.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.Exists(path)
                    && JsonSerializer.Deserialize(File.ReadAllText(path), RunStateJsonContext.Default.RunStatus)
                        is { } status
                    ? (status.Totals is { } totals ? status with { Totals = totals.WithUnifiedScore() } : status)
                    : null;
            }
            catch (IOException) when (attempt < 5)
            {
                // A few tries, not a deadline: a synchronous pause is all the read needs.
#pragma warning disable RS0030
                Thread.Sleep(20);
#pragma warning restore RS0030
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>Every run folder under <paramref name="repoDir"/> that has a status, newest first.</summary>
    public static IReadOnlyList<(string Dir, RunStatus Status)> List(string repoDir)
    {
        var runs = RunsDir(repoDir);
        if (!Directory.Exists(runs))
        {
            return [];
        }

        return Directory.EnumerateDirectories(runs)
            .Select(d => (Dir: d, Status: Read(d)))
            .Where(r => r.Status is not null)
            .Select(r => (r.Dir, r.Status!))
            .OrderByDescending(r => r.Item2.StartedAt)
            .ThenByDescending(r => r.Item2.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The run <paramref name="id"/> names, or the latest when it is null; null when there is none.</summary>
    public static (string Dir, RunStatus Status)? Find(string repoDir, string? id)
    {
        if (id is null)
        {
            return List(repoDir) is [var latest, ..] ? latest : null;
        }

        if (!IsValidId(id))
        {
            return null;
        }

        var dir = RunDir(repoDir, id);
        return Read(dir) is { } status ? (dir, status) : null;
    }

    /// <summary>Deletes the oldest ended runs beyond <see cref="KeepEnded"/>, so the folder doesn't grow without end.
    /// A run still going is never touched.</summary>
    public static void Prune(string repoDir, TimeProvider time)
    {
        foreach (var (dir, _) in List(repoDir).Where(r => RunPhase.IsFinal(Live(r.Status, time).Phase)).Skip(KeepEnded))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A report open in a viewer, say: the next run tries again.
            }
        }
    }

    /// <summary>The status as it stands: one that hasn't ended but whose process is gone ended unexpectedly. Its
    /// process can't say so any more, so every reader concludes it the same way.</summary>
    public static RunStatus Live(RunStatus status, TimeProvider time) =>
        RunPhase.IsFinal(status.Phase) || IsAlive(status, time)
            ? status
            : CancelRequested(RunDir(status.Directory, status.Id))
                ? status with
                {
                    Phase = RunPhase.Cancelled,
                    CancelRequested = true,
                    Outcome = "cancelled: the run's process ended before it could record how far it got (see the log)",
                }
                : status with
                {
                    Phase = RunPhase.Failed,
                    Outcome = "the run's process ended unexpectedly, before it could record an outcome (see the log)",
                };

    /// <summary>Whether the run's supervisor is still running. A run so young it has no pid yet counts as alive for a
    /// minute: <c>mutato run --detach</c> is still starting it.</summary>
    public static bool IsAlive(RunStatus status, TimeProvider time)
    {
        if (status.Pid is not { } pid)
        {
            // A start time in the future is no young run: a status nobody here wrote.
            var age = time.GetLocalNow() - status.StartedAt;
            return age >= TimeSpan.FromSeconds(-5) && age < TimeSpan.FromMinutes(1);
        }
        // Every supervisor records when it started. A pid without that, or the init process, is not one of ours.
        if (pid <= 1 || status.PidStartedAt is not { } started)
        {
            return false;
        }

        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited)
            {
                return false;
            }
            // A pid the OS has handed to another process since.
            return Math.Abs((new DateTimeOffset(p.StartTime) - started).TotalSeconds) < 2;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>The last <paramref name="lines"/> lines of the run's log, for a run that failed: usually the error.
    /// </summary>
    public static IReadOnlyList<string> LogTail(string runDir, int lines = 20)
    {
        var path = LogPath(runDir);
        try
        {
            if (!File.Exists(path))
            {
                return [];
            }

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // The tail of a long log: only its last 64 KiB are read.
            const int window = 64 * 1024;
            if (fs.Length > window)
            {
                fs.Seek(-window, SeekOrigin.End);
            }
            using var reader = new StreamReader(fs);
            var text = reader.ReadToEnd();
            var all = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            if (fs.Length > window && all.Count > 0)
            {
                all.RemoveAt(0); // cut mid-line
            }
            while (all.Count > 0 && all[^1].Length == 0)
            {
                all.RemoveAt(all.Count - 1);
            }
            return all.Skip(Math.Max(0, all.Count - lines)).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}

/// <summary>
/// One mutate run at a time per clone: an OS lock on a file in the clone's git common directory, which every
/// worktree shares (outside git, in the directory's own <c>.mutato/runs/</c>). Nothing a shell sets, such as
/// <c>MUTATO_CACHE_DIR</c>, can move it, so two shells can't take two locks. The OS drops it when the holder dies, so
/// a crashed run never leaves the clone locked. Beside it, the holder writes which run it is.
/// </summary>
internal sealed class RunLock : IDisposable
{
    private readonly FileStream held;
    private readonly string infoPath;

    private RunLock(FileStream held, string infoPath)
    {
        this.held = held;
        this.infoPath = infoPath;
    }

    public static string LockPath(string repoDir) =>
        HistoryStore.CommonDir(repoDir) is { } common
            ? Path.Combine(common, "mutato", "run.lock")
            : Path.Combine(RunStore.RunsDir(repoDir), ".run.lock");

    /// <summary>Takes the clone's lock for run <paramref name="id"/>, or returns null with the run that holds it
    /// (null too when the holder hasn't said yet).</summary>
    public static RunLock? TryAcquire(string repoDir, string id, string runDir, TimeProvider time,
        out RunLockInfo? holder)
    {
        var path = LockPath(repoDir);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // A reader's probe (Holder) takes the lock for an instant: a short wait rides over one.
        if (FileLock.TryAcquire(
                path,
                TimeSpan.FromMilliseconds(500),
                TimeSpan.FromMilliseconds(50),
                time) is not { } fs)
        {
            holder = ReadInfo(path + ".json");
            return null;
        }

        holder = null;
        var info = new RunLockInfo { Id = id, RunDir = runDir, Pid = Environment.ProcessId };
        AtomicFile.WriteAllText(
            path + ".json",
            JsonSerializer.Serialize(info, RunStateJsonContext.Default.RunLockInfo));
        return new RunLock(fs, path + ".json");
    }

    /// <summary>The run holding the clone's lock, or null when none is: takes the lock for an instant to find out.
    /// </summary>
    public static RunLockInfo? Holder(string repoDir)
    {
        var path = LockPath(repoDir);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return null;
        }
        catch (IOException)
        {
            return ReadInfo(path + ".json") ?? new RunLockInfo { Id = "?", RunDir = "?" };
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static RunLockInfo? ReadInfo(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize(File.ReadAllText(path), RunStateJsonContext.Default.RunLockInfo)
                : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        // The info file goes first: once the lock is free, a newcomer may write its own.
        try
        {
            File.Delete(infoPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        held.Dispose();
    }
}
