using System.Text.Json;
using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Records;
using Mutato.Cli.Sweep;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Presentation;

/// <summary>
/// A run's UI with the window listening in (<c>--gui</c>, <c>--gui-feed</c>): every event goes on to the UI
/// unchanged, so the terminal reads the same with or without it, and is written to the feed as FEED.md describes.
/// The same pattern as <see cref="ReportingRunUi"/>, and outside it.
/// <para>
/// The feed's phases come from the events: the coverage pass starts with <see cref="BaselineStarted"/>, hands over
/// to the recheck at <see cref="RecheckStarted"/>, and whichever pass is running ends at
/// <see cref="BaselineResult"/>, which follows both.
/// </para>
/// </summary>
internal sealed class GuiRunUi : RunUi
{
    private readonly RunUi inner;
    private readonly GuiSession session;
    private readonly GuiFeed feed;
    private readonly TimeProvider time;
    private long passBegan;
    private long sweepBegan;
    private long lastCoverageTick;
    private bool rechecking;
    private long? overlappedRecheckBegan;
    private string coverageSeconds = "";
    private SweepEta? eta;
    private ITimer? etaTimer;

    public GuiRunUi(RunUi inner, GuiSession session)
    {
        this.inner = inner;
        this.session = session;
        feed = session.Feed;
        time = session.Time;
        passBegan = sweepBegan = time.GetTimestamp();
        session.RouteNotes(inner.Note);
    }

    public override void CatalogReady(string target, int total, int sourceMapped, string scope, int warm, int cold,
        int workers)
    {
        inner.AbortRequested = AbortRequested;
        inner.CatalogReady(target, total, sourceMapped, scope, warm, cold, workers);
    }

    public override void Catalog(IReadOnlyList<Mutant> catalog)
    {
        inner.Catalog(catalog);
        var files = catalog.Where(m => m.Source is not null).Select(m => m.Source!.File).Distinct().Count();
        feed.Emit("catalog", w => WriteCatalog(w, catalog, ReadSource));
        session.Phase("mutants", "done", $"{catalog.Count:N0} in {files} file{(files == 1 ? "" : "s")}");
    }

    public override bool WantsCoverage => true;

    public override void CoverageKnown(IReadOnlyCollection<int> uncovered, IReadOnlyDictionary<int, int> covering)
    {
        inner.CoverageKnown(uncovered, covering);
        feed.Emit("covered", w =>
        {
            w.WriteStartArray("uncovered");
            foreach (var id in uncovered.Order())
            {
                w.WriteNumberValue(id);
            }
            w.WriteEndArray();
            w.WriteStartObject("covering");
            foreach (var (id, n) in covering.OrderBy(kv => kv.Key))
            {
                w.WriteNumber(id.ToString(System.Globalization.CultureInfo.InvariantCulture), n);
            }
            w.WriteEndObject();
        });
    }

    public override void BaselineStarted()
    {
        inner.BaselineStarted();
        rechecking = false;
        passBegan = time.GetTimestamp();
        session.Phase("coverage", "start");
    }

    public override void BaselineProgress(int done, int total)
    {
        inner.BaselineProgress(done, total);
        // A tenth of a second apart at most: a fast suite reports thousands a second.
        var now = Clock.NowMs(time);
        var last = Interlocked.Read(ref lastCoverageTick);
        if (now - last < 100 || Interlocked.CompareExchange(ref lastCoverageTick, now, last) != last)
        {
            return;
        }
        feed.Emit("coverage", w =>
        {
            w.WriteNumber("done", done);
            w.WriteNumber("total", total);
        }, progress: true);
    }

    public override void BaselineResult(bool green, int passed, int failed, int cases)
    {
        inner.BaselineResult(green, passed, failed, cases);
        feed.Emit("baseline", w =>
        {
            w.WriteBoolean("green", green);
            w.WriteNumber("passed", passed);
            w.WriteNumber("failed", failed);
            w.WriteNumber("cases", cases);
        });
        var seconds = RunCards.Seconds(time.GetElapsedTime(passBegan).TotalSeconds);
        var state = green ? "done" : "failed";
        if (rechecking)
        {
            // The first pass's count is only known now, after both passes: its row gets it.
            if (green)
            {
                session.Phase("coverage", "done", $"{BaselineCount(passed, cases)} · {coverageSeconds}");
            }
            session.Phase("recheck", state, green ? seconds : $"{failed} failed");
        }
        else
        {
            session.Phase("coverage", state, green ? $"{BaselineCount(passed, cases)} · {seconds}"
                : passed == 0 && failed == 0 ? "no tests ran" : $"{failed} failed");
        }
    }

    public override void Note(string line)
    {
        inner.Note(line);
        session.Note(line);
    }

    public override void SuiteCovering(string suite, int index, int count)
    {
        inner.SuiteCovering(suite, index, count);
        Suite(suite, index, count, "coverage");
    }

    public override void SuiteSweeping(string suite, int index, int count)
    {
        inner.SuiteSweeping(suite, index, count);
        Suite(suite, index, count, "sweep");
    }

    private void Suite(string name, int index, int count, string stage) =>
        feed.Emit("suite", w =>
        {
            w.WriteString("name", name);
            w.WriteNumber("index", index);
            w.WriteNumber("count", count);
            w.WriteString("stage", stage);
        });

    public override void RecheckStarted(string line, bool overlapped = false)
    {
        inner.RecheckStarted(line, overlapped);
        if (overlapped)
        {
            session.Phase("recheck", "start");
            session.Note(line);
            overlappedRecheckBegan = time.GetTimestamp();
            return;
        }
        coverageSeconds = RunCards.Seconds(time.GetElapsedTime(passBegan).TotalSeconds);
        session.Phase("coverage", "done", coverageSeconds);
        session.Phase("recheck", "start");
        session.Note(line);
        rechecking = true;
        passBegan = time.GetTimestamp();
    }

    public override void RecheckFinished()
    {
        inner.RecheckFinished();
        if (overlappedRecheckBegan is { } began)
        {
            overlappedRecheckBegan = null;
            session.Phase("recheck", "done", RunCards.Seconds(time.GetElapsedTime(began).TotalSeconds));
        }
    }

    public override void ColdSuiteStarted(Mutant m)
    {
        inner.ColdSuiteStarted(m);
        Cold(m.Id, "suite");
    }

    public override void SweepStarted(int warmCovered, int noCoverage, int coldCount, int coldHardKillMs, SweepEta eta)
    {
        inner.SweepStarted(warmCovered, noCoverage, coldCount, coldHardKillMs, eta);
        session.Phase("sweep", "start");
        feed.Emit("sweep", w =>
        {
            w.WriteNumber("warm", warmCovered);
            w.WriteNumber("no_coverage", noCoverage);
            w.WriteNumber("cold", coldCount);
            w.WriteNumber("cold_hard_kill_ms", coldHardKillMs);
        });
        // The inner UI feeds the estimate the sweep's events; this only reads it, on a clock of its own started at
        // the same moment, once a second.
        this.eta = eta;
        sweepBegan = time.GetTimestamp();
        etaTimer?.Dispose();
        etaTimer = time.CreateTimer(_ => Eta(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    private void Eta()
    {
        if (eta?.Remaining(time.GetElapsedTime(sweepBegan).TotalMilliseconds) is not { } left)
        {
            return;
        }
        feed.Emit("eta", w => w.WriteNumber("left_ms", Math.Round(left.TotalMilliseconds)), progress: true);
    }

    public override void WarmStarted(int lane, Mutant m)
    {
        inner.WarmStarted(lane, m);
        Warm(lane, m.Id, "start");
    }

    public override void WarmFinished(int lane, Mutant m, MutantStatus status, bool coopTimeout, bool hardKill,
        bool guardKill)
    {
        inner.WarmFinished(lane, m, status, coopTimeout, hardKill, guardKill);
        Warm(lane, m.Id, "done", w =>
        {
            w.WriteString("status", Status(status, inferred: coopTimeout || hardKill));
            w.WriteBoolean("coop", coopTimeout);
            w.WriteBoolean("hard", hardKill);
        });
    }

    public override void WarmRequeued(int lane, Mutant m)
    {
        inner.WarmRequeued(lane, m);
        Warm(lane, m.Id, "requeue");
    }

    private void Warm(int lane, int id, string state, Action<Utf8JsonWriter>? more = null) =>
        feed.Emit("warm", w =>
        {
            w.WriteNumber("lane", lane - 1); // the run numbers lanes from 1, the feed from 0
            w.WriteNumber("id", id);
            w.WriteString("state", state);
            more?.Invoke(w);
        });

    public override void Respawn(int lane)
    {
        inner.Respawn(lane);
        feed.Emit("respawn", w => w.WriteNumber("lane", lane - 1));
    }

    public override void ColdQueued(Mutant m)
    {
        inner.ColdQueued(m);
        Cold(m.Id, "queue");
    }

    public override void ColdStarted(Mutant m)
    {
        inner.ColdStarted(m);
        Cold(m.Id, "start");
    }

    public override void ColdFinished(Mutant m, MutantStatus status)
    {
        inner.ColdFinished(m, status);
        Cold(m.Id, "done", w => w.WriteString("status", Status(status)));
    }

    private void Cold(int id, string state, Action<Utf8JsonWriter>? more = null) =>
        feed.Emit("cold", w =>
        {
            w.WriteNumber("id", id);
            w.WriteString("state", state);
            more?.Invoke(w);
        });

    public override void WarmPhaseDone() => inner.WarmPhaseDone();

    public override async Task SweepDone()
    {
        await inner.SweepDone();
        StopEta();
        session.Phase("sweep", "done", RunCards.Seconds(time.GetElapsedTime(sweepBegan).TotalSeconds));
    }

    public override void Verdicts(RunOutcome outcome)
    {
        inner.Verdicts(outcome);
        session.Phase("report", "start");
        feed.Emit("verdicts", w => WriteVerdicts(w, outcome));
    }

    public override void Summary(RunSummary summary)
    {
        inner.Summary(summary);
        feed.Emit("summary", w => WriteSummary(w, summary));
    }

    public override void Report(string text)
    {
        inner.Report(text);
        foreach (var line in text.Split('\n'))
        {
            session.Note(line);
        }
    }

    public override async Task StopAsync()
    {
        StopEta();
        await inner.StopAsync();
        // The run's UI is gone: what the feed has left to say goes back to the setup log's plain lines.
        session.RouteNotes(null);
    }

    private void StopEta()
    {
        etaTimer?.Dispose();
        etaTimer = null;
    }

    // ---- the payloads ---------------------------------------------------------------------------------------------

    /// <summary>A verdict as the feed names it. A kill the run inferred from a budget (a coop-timeout or a hard
    /// kill) is a <c>timeout</c>: it is scored as a kill, but the window shows it apart.</summary>
    internal static string Status(MutantStatus s, bool inferred = false) => s switch
    {
        MutantStatus.Killed when inferred => "timeout",
        MutantStatus.Killed => "killed",
        MutantStatus.Survived => "survived",
        MutantStatus.NoCoverage => "no_coverage",
        MutantStatus.Timeout => "timeout",
        MutantStatus.CompileError => "compile_error",
        _ => "pending",
    };

    /// <summary>A mutated file's text, as the spans index it (CRLF to LF, as the HTML report reads it); empty when it
    /// can't be read.</summary>
    internal static string ReadSource(string file)
    {
        try
        {
            return File.ReadAllText(file).Replace("\r\n", "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                                      or NotSupportedException)
        {
            return "";
        }
    }

    /// <summary>The <c>catalog</c> event's fields: the mutated files relative to their common directory, with their
    /// text, and each mutant pointing into them.</summary>
    internal static void WriteCatalog(Utf8JsonWriter w, IReadOnlyList<Mutant> catalog, Func<string, string> read)
    {
        var paths = catalog.Where(m => m.Source is not null)
            .Select(m => Path.GetFullPath(m.Source!.File))
            .Distinct(PathCanon.Comparer)
            .Order(StringComparer.Ordinal)
            .ToList();
        var index = new Dictionary<string, int>(PathCanon.Comparer);
        for (var i = 0; i < paths.Count; i++)
        {
            index[paths[i]] = i;
        }
        var root = CommonDirectory(paths);

        w.WriteString("root", root.Replace('\\', '/'));
        w.WriteStartArray("files");
        foreach (var p in paths)
        {
            w.WriteStartObject();
            // No common root (two Windows drives): each path whole, as FEED.md says, since a relative path needs one.
            w.WriteString("path", (root.Length > 0 ? Path.GetRelativePath(root, p) : p).Replace('\\', '/'));
            w.WriteString("lang", Lang(p));
            w.WriteString("text", read(p));
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteStartArray("mutants");
        foreach (var m in catalog)
        {
            w.WriteStartObject();
            w.WriteNumber("id", m.Id);
            if (m.Source is { } s)
            {
                w.WriteNumber("file", index[Path.GetFullPath(s.File)]);
                w.WriteStartArray("span");
                w.WriteNumberValue(s.StartLine);
                w.WriteNumberValue(s.StartColumn);
                w.WriteNumberValue(s.EndLine);
                w.WriteNumberValue(s.EndColumn);
                w.WriteEndArray();
            }
            else
            {
                w.WriteNumber("file", -1);
            }
            w.WriteString("location", m.Location);
            w.WriteString("op", m.Operator);
            w.WriteString("symbol", m.Symbol);
            if (m.Replacement is { } r)
            {
                w.WriteString("replacement", r);
            }
            w.WriteString("route", m.RunsOncePerProcess ? "cold" : "warm");
            w.WriteBoolean("data", m.IsData);
            if (m.Idiom is { } idiom)
            {
                w.WriteString("idiom", idiom);
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    internal static string Lang(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".fs" or ".fsi" or ".fsx" ? "fsharp" : "csharp";

    /// <summary>The longest directory every path is under: the one file's own directory when there is one file, and
    /// empty when there are none or they share no root (two Windows drives).</summary>
    internal static string CommonDirectory(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return "";
        }
        var dirs = paths.Select(p => Path.GetDirectoryName(p) ?? "").ToList();
        var common = dirs[0];
        foreach (var d in dirs.Skip(1))
        {
            while (common.Length > 0 && !Under(d, common))
            {
                common = Path.GetDirectoryName(common) ?? "";
            }
        }
        return common;

        static bool Under(string dir, string root) =>
            PathCanon.Comparer.Equals(dir, root)
            || (dir.Length > root.Length
                && dir.StartsWith(root, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal)
                && (root.EndsWith(Path.DirectorySeparatorChar) || dir[root.Length] == Path.DirectorySeparatorChar
                    || dir[root.Length] == Path.AltDirectorySeparatorChar));
    }

    /// <summary>The <c>verdicts</c> event's fields: every mutant of the catalog with its final status, and for a
    /// kill the test that scored it. <c>reason</c> is the verdict's provenance line, as the report gives it.
    /// </summary>
    internal static void WriteVerdicts(Utf8JsonWriter w, RunOutcome outcome)
    {
        w.WriteStartArray("mutants");
        foreach (var m in outcome.Catalog)
        {
            var v = outcome.Verdicts.GetValueOrDefault(m.Id);
            w.WriteStartObject();
            w.WriteNumber("id", m.Id);
            w.WriteString("status", Status(v.Status, v.Inferred));
            if (v.KilledBy is { } killer)
            {
                w.WriteString("killed_by", killer);
            }
            if (v.Reason is { } reason)
            {
                w.WriteString("reason", reason);
            }
            if (v.Millis > 0)
            {
                w.WriteNumber("elapsed_ms", v.Millis);
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    internal static void WriteSummary(Utf8JsonWriter w, RunSummary s)
    {
        var (score, measured) = SummaryRenderer.MeasuredScore(s);
        if (measured)
        {
            w.WriteNumber("score", Math.Round(score, 1));
        }
        else
        {
            w.WriteNull("score");
        }
        w.WriteNumber("killed", s.Killed);
        w.WriteNumber("survived", s.Survived);
        w.WriteNumber("timeout", s.Timeouts);
        w.WriteNumber("no_coverage", s.NoCoverage);
        w.WriteNumber("compile_error", 0);
        w.WriteNumber("unverified", s.Unverified);
        w.WriteNumber("unconfirmed", s.Unconfirmed);
        w.WriteNumber("pending", Math.Max(0, s.Scored - s.Killed - s.Survived - s.NoCoverage - s.LeftOut));
        w.WriteBoolean("aborted", s.Aborted);
        w.WriteNumber("total_s", Math.Round(s.TotalS, 1));
        if (s.HtmlPath is { } html)
        {
            w.WriteString("html", html);
        }
    }
}
