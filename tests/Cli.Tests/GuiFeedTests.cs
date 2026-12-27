using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>The window's feed (docs/run-gui/FEED.md): its writer, the run events it is made from, and the window's
/// launch rules. A test that starts a <see cref="GuiSession"/> runs with no other: the session is the process's while it
/// lives, so a line any other test prints would land in its feed.</summary>
public class GuiFeedTests
{
    private sealed class FailingStream : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("broken pipe");

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
            ValueTask.FromException(new IOException("broken pipe"));
    }

    /// <summary>A reader that stopped with its pipe still open: a write waits until the stream is closed under it.</summary>
    private sealed class StalledStream : MemoryStream
    {
        private readonly ManualResetEventSlim closed = new();

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            closed.Wait();
            throw new ObjectDisposedException(nameof(StalledStream));
        }

        protected override void Dispose(bool disposing)
        {
            closed.Set();
            base.Dispose(disposing);
        }
    }

    /// <summary>A reader that keeps up, and says when each write has landed.</summary>
    private sealed class SignallingStream : MemoryStream
    {
        public readonly SemaphoreSlim Wrote = new(0);

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            base.Write(buffer);
            Wrote.Release();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            base.Write(buffer, offset, count);
            Wrote.Release();
        }
    }

    /// <summary>Notes whether any write came from a thread-pool thread.</summary>
    private sealed class PoolWatchingStream : MemoryStream
    {
        public volatile bool WroteOnPool;

        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);

        public override void Write(byte[] buffer, int offset, int count)
        {
            WroteOnPool |= Thread.CurrentThread.IsThreadPoolThread;
            base.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            WroteOnPool = true;
            return base.WriteAsync(buffer, offset, count, ct);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            WroteOnPool = true;
            return base.WriteAsync(buffer, ct);
        }
    }

    /// <summary>Records what reaches the terminal's UI, so the window can be seen to change none of it.</summary>
    private sealed class RecordingUi : RunUi
    {
        public readonly List<string> Calls = [];

        public override void CatalogReady(string target, int total, int sourceMapped, string scope, int warm, int cold,
            int workers) => Calls.Add($"catalog-ready {total}");

        public override void BaselineStarted() => Calls.Add("baseline-started");
        public override void BaselineProgress(int done, int total) => Calls.Add($"progress {done}/{total}");
        public override void BaselineResult(bool green, int passed, int failed, int cases) =>
            Calls.Add($"baseline {green}");
        public override void Note(string line) => Calls.Add($"note {line}");
        public override void SweepStarted(int warmCovered, int noCoverage, int coldCount, int coldHardKillMs,
            SweepEta eta) => Calls.Add("sweep");
        public override void WarmStarted(int lane, Mutant m) => Calls.Add($"warm-start {lane} {m.Id}");
        public override void WarmFinished(int lane, Mutant m, MutantStatus status, bool coopTimeout, bool hardKill,
            bool guardKill) =>
            Calls.Add($"warm-done {lane} {m.Id} {status}");
        public override void WarmRequeued(int lane, Mutant m) => Calls.Add($"requeue {lane} {m.Id}");
        public override void Respawn(int lane) => Calls.Add($"respawn {lane}");
        public override void ColdQueued(Mutant m) => Calls.Add($"cold-queue {m.Id}");
        public override void ColdStarted(Mutant m) => Calls.Add($"cold-start {m.Id}");
        public override void ColdFinished(Mutant m, MutantStatus status) => Calls.Add($"cold-done {m.Id} {status}");
        public override void WarmPhaseDone() => Calls.Add("warm-phase-done");
        public override Task SweepDone()
        {
            Calls.Add("sweep-done");
            return Task.CompletedTask;
        }
        public override void Summary(RunSummary summary) => Calls.Add("summary");
        public override void Report(string text) => Calls.Add($"report {text}");
        public override Task StopAsync() => Task.CompletedTask;
    }

    private static string Scratch()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mutato-gui-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static List<JsonNode> Lines(byte[] bytes) =>
        Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!).ToList();

    private static Mutant M(int id, string? file, int line = 3, string method = "M") => new()
    {
        Id = id,
        DeclaringType = "T",
        MethodName = method,
        Operator = "Relational",
        Symbol = ">  ->  >=",
        Replacement = ">=",
        Source = file is null ? null : new SourceInfo(file, line, 9, line, 10, "        if (a > b)"),
    };

    [Test]
    public async Task Each_event_is_one_line_with_ev_then_ms_in_snake_case()
    {
        var sink = new MemoryStream();
        var feed = new GuiFeed(TimeProvider.System, ("mem", sink));
        feed.Emit("hello", w => w.WriteNumber("cold_slots", 2));
        feed.Emit("note", w => w.WriteString("text", "multi\nline ← \"quoted\""));
        feed.Emit("end", w => w.WriteNumber("exit_code", 0));
        await feed.CloseAsync(TimeSpan.FromSeconds(5));

        var text = Encoding.UTF8.GetString(sink.ToArray());
        var raw = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await Assert.That(raw.Length).IsEqualTo(3);
        await Assert.That(text.EndsWith('\n')).IsTrue();
        // ev first, ms second: a reader can switch on the start of a line.
        await Assert.That(raw[0]).StartsWith("{\"ev\":\"hello\",\"ms\":");
        await Assert.That(raw[2]).StartsWith("{\"ev\":\"end\",\"ms\":");
        // Readable, not HTML-escaped: the feed is never embedded in a page.
        await Assert.That(raw[1]).Contains("←");

        var lines = Lines(sink.ToArray());
        await Assert.That(lines[0]["cold_slots"]!.GetValue<int>()).IsEqualTo(2);
        await Assert.That(lines[1]["text"]!.GetValue<string>()).IsEqualTo("multi\nline ← \"quoted\"");
        var ms = lines.Select(l => l["ms"]!.GetValue<double>()).ToList();
        await Assert.That(ms.Zip(ms.Skip(1)).All(p => p.First <= p.Second)).IsTrue();
    }

    [Test]
    public async Task An_event_with_no_fields_still_carries_ms()
    {
        await Assert.That(GuiFeed.Line("end", 12.34, null)).IsEqualTo("{\"ev\":\"end\",\"ms\":12.3}");
        await Assert.That(GuiFeed.Line("x", 0, w => w.WriteBoolean("a", true)))
            .IsEqualTo("{\"ev\":\"x\",\"ms\":0,\"a\":true}");
    }

    [Test]
    public async Task Lines_from_many_threads_stay_in_the_order_of_their_ms()
    {
        var sink = new MemoryStream();
        var feed = new GuiFeed(TimeProvider.System, ("mem", sink));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(lane => Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
            {
                feed.Emit("warm", w => w.WriteNumber("lane", lane));
            }
        })));
        await feed.CloseAsync(TimeSpan.FromSeconds(5));

        var ms = Lines(sink.ToArray()).Select(l => l["ms"]!.GetValue<double>()).ToList();
        await Assert.That(ms.Count).IsEqualTo(1600);
        await Assert.That(ms.Zip(ms.Skip(1)).All(p => p.First <= p.Second)).IsTrue();
    }

    [Test]
    public async Task A_broken_sink_is_dropped_once_and_the_others_carry_on()
    {
        var good = new MemoryStream();
        var feed = new GuiFeed(TimeProvider.System, ("window", new FailingStream()), ("file", good));
        var lost = new List<string>();
        feed.SinkLost += lost.Add;

        for (var i = 0; i < 50; i++)
        {
            feed.Emit("warm", w => w.WriteNumber("id", i));
            await Task.Yield();
        }
        await feed.CloseAsync(TimeSpan.FromSeconds(5));
        // Emitting after close is a no-op, not an error.
        feed.Emit("late");

        await Assert.That(lost).IsEquivalentTo(new[] { "window" });
        await Assert.That(Lines(good.ToArray()).Count).IsEqualTo(50);
    }

    [Test]
    public async Task A_sink_that_stops_reading_is_dropped_once_its_backlog_passes_the_cap()
    {
        // The 200 lines come to more than the cap, and both sinks are sent all of them, so the good sink stays under
        // it only by keeping up. Each line is waited onto it before the next is sent: on a busy box its drain thread
        // can start late, and a backlog it built up meanwhile would drop it too.
        var good = new SignallingStream();
        var feed = new GuiFeed(TimeProvider.System, ("window", new StalledStream()), ("file", good))
        {
            MaxBacklog = 4_000
        };
        var lost = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        feed.SinkLost += name => lost.TrySetResult(name);

        for (var i = 0; i < 200; i++)
        {
            feed.Emit("warm", w => w.WriteNumber("id", i));
            await Assert.That(await good.Wrote.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
        }

        await Assert.That(await lost.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo("window");
        await feed.CloseAsync(TimeSpan.FromSeconds(5));
        await Assert.That(Lines(good.ToArray()).Count).IsEqualTo(200);
    }

    [Test]
    public async Task A_sink_drains_on_a_thread_of_its_own_not_the_pool()
    {
        // A run that keeps the pool busy must not starve the drain until close gives up on it, losing the whole feed
        // file: the drain writes synchronously from its own thread, so nothing it does waits on the pool.
        var sink = new PoolWatchingStream();
        var feed = new GuiFeed(TimeProvider.System, ("mem", sink));
        for (var i = 0; i < 20; i++)
        {
            feed.Emit("warm", w => w.WriteNumber("id", i));
            await Task.Yield();
        }
        await feed.CloseAsync(TimeSpan.FromSeconds(5));

        await Assert.That(Lines(sink.ToArray()).Count).IsEqualTo(20);
        await Assert.That(sink.WroteOnPool).IsFalse();
    }

    [Test]
    public async Task The_catalog_names_files_from_their_common_directory_with_their_spans()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "guicat", "src"));
        var x = Path.Combine(root, "X.cs");
        var y = Path.Combine(root, "sub", "Y.fs");
        var catalog = new[] { M(1, y, line: 7), M(2, x), M(3, null, method: ".cctor") };

        var node = JsonNode.Parse(GuiFeed.Line("catalog", 0,
            w => GuiRunUi.WriteCatalog(w, catalog, p => p == x ? "x\ntext" : "y")))!;

        await Assert.That(node["root"]!.GetValue<string>()).IsEqualTo(root.Replace('\\', '/'));
        var files = node["files"]!.AsArray();
        await Assert.That(files.Select(f => f!["path"]!.GetValue<string>())).IsEquivalentTo(new[]
        {
            "X.cs",
            "sub/Y.fs"
        });
        await Assert.That(files[0]!["text"]!.GetValue<string>()).IsEqualTo("x\ntext");
        await Assert.That(files[1]!["lang"]!.GetValue<string>()).IsEqualTo("fsharp");

        var mutants = node["mutants"]!.AsArray();
        var first = mutants[0]!;
        await Assert.That(first["id"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(first["file"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(first["span"]!.AsArray().Select(n => n!.GetValue<int>())).IsEquivalentTo(new[]
        {
            7,
            9,
            7,
            10
        });
        await Assert.That(first["replacement"]!.GetValue<string>()).IsEqualTo(">=");
        await Assert.That(first["route"]!.GetValue<string>()).IsEqualTo("warm");
        var unmapped = mutants[2]!;
        await Assert.That(unmapped["file"]!.GetValue<int>()).IsEqualTo(-1);
        await Assert.That(unmapped["route"]!.GetValue<string>()).IsEqualTo("cold");
        await Assert.That(unmapped["location"]!.GetValue<string>()).IsEqualTo("T..cctor");
    }

    [Test]
    public async Task The_common_directory_of_one_file_is_its_own()
    {
        var a = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "guicat", "a", "A.cs"));
        var ab = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "guicat", "ab", "B.cs"));
        await Assert.That(GuiRunUi.CommonDirectory([a])).IsEqualTo(Path.GetDirectoryName(a)!);
        // "a" is not a parent of "ab" just because it is a prefix of it.
        await Assert.That(GuiRunUi.CommonDirectory([a, ab]))
            .IsEqualTo(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "guicat")));
        await Assert.That(GuiRunUi.CommonDirectory([])).IsEqualTo("");
    }

    [Test]
    public async Task A_kill_the_run_inferred_from_a_budget_reads_as_a_timeout()
    {
        await Assert.That(GuiRunUi.Status(MutantStatus.Killed)).IsEqualTo("killed");
        await Assert.That(GuiRunUi.Status(MutantStatus.Killed, inferred: true)).IsEqualTo("timeout");
        await Assert.That(GuiRunUi.Status(MutantStatus.NoCoverage)).IsEqualTo("no_coverage");
        await Assert.That(GuiRunUi.Status(MutantStatus.CompileError)).IsEqualTo("compile_error");
        await Assert.That(GuiRunUi.Status(MutantStatus.Pending)).IsEqualTo("pending");
    }

    [Test, NotInParallel]
    public async Task A_run_becomes_the_feed_and_the_terminal_hears_every_event_unchanged()
    {
        var dir = Scratch();
        try
        {
            var feedPath = Path.Combine(dir, "run.feed.jsonl");
            var source = Path.Combine(dir, "X.cs");
            File.WriteAllText(
                source,
                "class X\r\n{\r\n    int F(int a, int b) { if (a > b) return 1; return 0; }\r\n}\r\n");
            var catalog = new[] { M(1, source), M(2, source), M(3, source, method: ".cctor") };

            await using var session = GuiSession.Start(
                window: false,
                feedPath,
                "X ← X.Tests",
                lanes: 2,
                coldSlots: 1,
                TimeProvider.System)!;
            var inner = new RecordingUi();
            var ui = new GuiRunUi(inner, session);

            ui.CatalogReady("X", 3, 3, "all types", 2, 1, 2);
            ui.Catalog(catalog);
            ui.BaselineStarted();
            ui.BaselineResult(true, 4, 0, 4);
            ui.CoverageKnown([2], new Dictionary<int, int> { [1] = 3 });
            ui.SweepStarted(
                1,
                1,
                1,
                15000,
                new SweepEta(new Dictionary<int, double> { [1] = 10 }, 1, 100, 1, TimeProvider.System));
            ui.WarmStarted(1, catalog[0]);
            ui.WarmFinished(1, catalog[0], MutantStatus.Killed, coopTimeout: false, hardKill: false, guardKill: false);
            ui.WarmRequeued(1, catalog[0]);
            ui.WarmStarted(2, catalog[0]);
            ui.WarmFinished(2, catalog[0], MutantStatus.Killed, coopTimeout: true, hardKill: false, guardKill: false);
            ui.Respawn(2);
            ui.ColdStarted(catalog[2]);
            ui.ColdSuiteStarted(catalog[2]);
            ui.ColdFinished(catalog[2], MutantStatus.Survived);
            ui.WarmPhaseDone();
            await ui.SweepDone();
            ui.Note("  a note");

            var ledger = new VerdictLedger();
            ledger.Record(1, MutantStatus.Killed, 12, killedBy: "XTests.F", reason: "warm lane: F failed");
            ledger.Record(2, MutantStatus.NoCoverage);
            ledger.Record(3, MutantStatus.Survived);
            ui.Verdicts(ledger.Snapshot(catalog));
            ui.Summary(new RunSummary(Scored: 3, Killed: 1, TimeoutCoop: 0, TimeoutHard: 0, Survived: 1, NoCoverage: 1,
                Score: 50, ThresholdBreak: null, ThresholdHigh: null, Workers: 2, Respawns: 1, WarmCovered: 1,
                MsPerMutant: 10, Cold: 1, BuildS: 1, CoverageS: 1, WarmS: 1, ColdS: 1, TotalS: 4, HardUnguarded: 0,
                HardGuarded: 0, DataKilled: 0, DataDenom: 0, AuditS: 0, AuditSampled: 0, AuditDiverged: 0,
                AuditFlaky: 0, SuiteIdempotent: true, FirstTouchFound: 0, FirstTouchRerouted: 0,
                CandidatesCollected: 0, CandidatesKept: 0, CandidateFilesReverted: 0, HtmlPath: null));
            await ui.StopAsync();
            session.End(0);
            await session.DisposeAsync();

            // Everything reached the terminal's UI, in order, and nothing else did.
            await Assert.That(string.Join(" | ", inner.Calls)).IsEqualTo(string.Join(" | ",
                "catalog-ready 3", "baseline-started", "baseline True", "sweep", "warm-start 1 1", "warm-done 1 1 Killed",
                "requeue 1 1", "warm-start 2 1", "warm-done 2 1 Killed", "respawn 2", "cold-start 3", "cold-done 3 Survived",
                "warm-phase-done", "sweep-done", "note   a note", "summary"));

            var lines = Lines(File.ReadAllBytes(feedPath));
            var evs = lines.Select(l => l["ev"]!.GetValue<string>()).ToList();
            await Assert.That(evs[0]).IsEqualTo("hello");
            await Assert.That(evs[^1]).IsEqualTo("end");
            await Assert.That(evs.IndexOf("verdicts")).IsLessThan(evs.IndexOf("summary"));
            await Assert.That(evs.IndexOf("summary")).IsLessThan(evs.IndexOf("end"));
            await Assert.That(evs.IndexOf("catalog")).IsLessThan(evs.IndexOf("warm"));

            var hello = lines[0];
            await Assert.That(hello["schema"]!.GetValue<int>()).IsEqualTo(GuiFeed.Schema);
            await Assert.That(hello["title"]!.GetValue<string>()).IsEqualTo("X ← X.Tests");

            // The source as the spans index it: CRLF read as LF.
            var file = lines.Single(l => l["ev"]!.GetValue<string>() == "catalog")["files"]![0]!;
            await Assert.That(file["text"]!.GetValue<string>()).DoesNotContain("\r");

            var warm = lines.Where(l => l["ev"]!.GetValue<string>() == "warm")
                .Select(l => $"{l["state"]!.GetValue<string>()} {l["status"]?.GetValue<string>()}".Trim()).ToList();
            await Assert.That(string.Join(" | ", warm)).IsEqualTo(
                "start | done killed | requeue | start | done timeout");

            // The run numbers lanes from 1; the feed counts from 0, so every lane is below hello's count.
            var lanes = lines.Where(l => l["ev"]!.GetValue<string>() is "warm" or "respawn")
                .Select(l => l["lane"]!.GetValue<int>()).ToList();
            await Assert.That(string.Join(" ", lanes)).IsEqualTo("0 0 0 1 1 1");

            var cold = lines.Where(l => l["ev"]!.GetValue<string>() == "cold")
                .Select(l => l["state"]!.GetValue<string>()).ToList();
            await Assert.That(string.Join(" | ", cold)).IsEqualTo("start | suite | done");

            var covered = lines.Single(l => l["ev"]!.GetValue<string>() == "covered");
            await Assert.That(covered["uncovered"]![0]!.GetValue<int>()).IsEqualTo(2);
            await Assert.That(covered["covering"]!["1"]!.GetValue<int>()).IsEqualTo(3);

            var verdicts = lines.Single(l => l["ev"]!.GetValue<string>() == "verdicts")["mutants"]!.AsArray();
            await Assert.That(verdicts[0]!["killed_by"]!.GetValue<string>()).IsEqualTo("XTests.F");
            await Assert.That(verdicts[1]!["status"]!.GetValue<string>()).IsEqualTo("no_coverage");

            var summary = lines.Single(l => l["ev"]!.GetValue<string>() == "summary");
            await Assert.That(summary["score"]!.GetValue<double>()).IsEqualTo(33.3);
            await Assert.That(lines[^1]["exit_code"]!.GetValue<int>()).IsEqualTo(0);

            // Every phase that started ended: the report's by the run's end.
            var phases = lines.Where(l => l["ev"]!.GetValue<string>() == "phase")
                .Select(l => (l["name"]!.GetValue<string>(), l["state"]!.GetValue<string>())).ToList();
            foreach (var (name, _) in phases.Where(p => p.Item2 == "start"))
            {
                await Assert.That(phases.Any(p => p.Item1 == name && p.Item2 == "done")).IsTrue();
            }
            await Assert.That(GuiSession.Current).IsNull();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test, NotInParallel]
    public async Task The_feed_its_estimate_and_its_phases_keep_the_runs_clock()
    {
        var dir = Scratch();
        try
        {
            var feedPath = Path.Combine(dir, "run.feed.jsonl");
            var time = new FakeTimeProvider();
            await using var session = GuiSession.Start(window: false, feedPath, "t", lanes: 1, coldSlots: 1, time)!;
            var ui = new GuiRunUi(new RecordingUi(), session);
            var eta = new SweepEta(new Dictionary<int, double> { [1] = 10, [2] = 10 }, 0, 100, 1, time);

            ui.SweepStarted(2, 0, 0, 15000, eta);
            time.Advance(TimeSpan.FromMilliseconds(SweepEta.MinWarmMs));
            eta.WarmStarted(1, 1, 0);
            eta.WarmFinished(1, 1, survived: false, SweepEta.MinWarmMs);
            // The estimate is read once a second, and has a reading from the next second on.
            time.Advance(TimeSpan.FromSeconds(1));
            await ui.SweepDone();
            await ui.StopAsync();
            session.End(0);
            await session.DisposeAsync();

            var lines = Lines(File.ReadAllBytes(feedPath));
            var estimate = lines.Single(l => l["ev"]!.GetValue<string>() == "eta");
            await Assert.That(estimate["ms"]!.GetValue<double>()).IsEqualTo(SweepEta.MinWarmMs + 1000);
            await Assert.That(estimate["left_ms"]!.GetValue<double>()).IsGreaterThan(0);
            var sweepDone = lines.Single(l => l["ev"]!.GetValue<string>() == "phase"
                && l["name"]!.GetValue<string>() == "sweep" && l["state"]!.GetValue<string>() == "done");
            await Assert.That(sweepDone["detail"]!.GetValue<string>()).IsEqualTo(
                RunCards.Seconds((SweepEta.MinWarmMs + 1000) / 1000));
            await Assert.That(lines[^1]["ms"]!.GetValue<double>()).IsEqualTo(SweepEta.MinWarmMs + 1000);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test, NotInParallel]
    public async Task Neither_flag_starts_no_session()
    {
        await Assert.That(GuiSession.Start(window: false, feedPath: null, "t", 1, 1, TimeProvider.System)).IsNull();
        await Assert.That(GuiSession.Current).IsNull();
    }

    [Test]
    public async Task The_window_is_MUTATO_GUI_else_the_one_beside_mutato()
    {
        var baseDir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "tool"));
        var exe = OperatingSystem.IsWindows() ? "mutato-gui.exe" : "mutato-gui";
        await Assert.That(GuiLauncher.BinaryPath(null, baseDir)).IsEqualTo(Path.Combine(baseDir, "gui", exe));
        await Assert.That(GuiLauncher.BinaryPath("", baseDir)).IsEqualTo(Path.Combine(baseDir, "gui", exe));
        var custom = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "custom-gui"));
        await Assert.That(GuiLauncher.BinaryPath(custom, baseDir)).IsEqualTo(custom);
    }

    [Test]
    public async Task Only_a_linux_session_can_lack_a_display()
    {
        var none = GuiLauncher.NoDisplay(_ => null);
        await Assert.That(none is not null).IsEqualTo(OperatingSystem.IsLinux());
        await Assert.That(GuiLauncher.NoDisplay(v => v == "WAYLAND_DISPLAY" ? "wayland-0" : null)).IsNull();
    }
}
