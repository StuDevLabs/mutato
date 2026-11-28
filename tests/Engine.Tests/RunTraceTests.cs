using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Engine.Tests;

/// <summary>
/// The run trace (docs/TRACING.md), read as a person reading a trace would: what a run did, what it
/// was doing when it hung or died, and that turning it on changed nothing about the run.
/// </summary>
public class RunTraceTests
{
    internal sealed record Trace(List<JsonNode> Lines)
    {
        public static Trace Read(string file) =>
            new(File.ReadAllLines(file).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!).ToList());

        private IEnumerable<JsonNode> Ev(string ev) => Lines.Where(l => (string?)l["ev"] == ev);

        public JsonNode? StopOf(string span) => Ev("stop").FirstOrDefault(s => (string?)s["span"] == span);

        /// <summary>Spans by name, each carrying its stop line's tags, or its start line's if it never stopped.</summary>
        public List<JsonNode> Spans(string name) =>
            Ev("start")
                .Where(s => (string?)s["name"] == name)
                .Select(s => StopOf((string)s["span"]!)?["tags"] ?? s["tags"]!)
                .ToList();

        public List<JsonNode> Points(string name) =>
            Ev("point").Where(p => (string?)p["name"] == name).Select(p => p["tags"]!).ToList();

        public List<string> Phases() => Spans("mutato.phase").Select(p => (string)p["phase"]!).ToList();

        public List<string> Unterminated() =>
            Ev("start").Where(s => StopOf((string)s["span"]!) is null).Select(s => (string)s["name"]!).ToList();
    }

    private static (ProcResult Result, string Report) RunIsolationFixture(string scratch,
        Dictionary<string, string> env, params string[] extra)
    {
        Harness.CleanFixture("TraceIsolation");
        var fx = Harness.Fixture("TraceIsolation");
        var report = Path.Combine(scratch, Guid.NewGuid().ToString("N") + ".json");
        var r = Harness.Mutate("TraceIsolation", env,
        [
            "--project", Path.Combine(fx, "TraceIsolation/TraceIsolation.csproj"),
            "--tests-project", Path.Combine(fx, "TraceIsolation.Tests/TraceIsolation.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            .. extra,
        ]);
        return (r, report);
    }

    private static string Verdicts(string report) =>
        string.Join(
            "\n",
            Harness
                .ParseReport(report)
                .OrderBy(m => m.Replacement + m.Status)
                .Select(m => m.Replacement + "=" + m.Status));

    [Test, NotInParallel("fixture:TraceIsolation")]
    public async Task A_traced_run_records_what_it_did_and_scores_the_same_as_an_untraced_one()
    {
        var scratch = Harness.ScratchDir("run-trace-full");
        var traceFile = Path.Combine(scratch, "trace.jsonl");
        var verdictLog = Path.Combine(scratch, "verdicts");

        var (plain, plainReport) = RunIsolationFixture(scratch, []);
        var (traced, tracedReport) = RunIsolationFixture(scratch, new Dictionary<string, string>
        {
            ["MUTATO_TRACE"] = traceFile,
            ["MUTATO_VERDICT_LOG"] = verdictLog,
        });

        // IsolationTests in the fixture would have turned the baseline red had the suite seen the trace.
        await Assert.That(plain.ExitCode).IsEqualTo(0).Because(plain.Merged);
        await Assert.That(traced.ExitCode).IsEqualTo(0).Because(traced.Merged);
        await Assert.That(Verdicts(tracedReport)).IsEqualTo(Verdicts(plainReport));

        var t = Trace.Read(traceFile);
        await Assert.That((int?)t.Lines[0]["schema"]).IsEqualTo(1);
        await Assert.That(t.Unterminated()).IsEmpty();

        var run = t.Spans("mutato.run").Single();
        await Assert.That((string?)run["requested_host"]).IsEqualTo("auto");
        await Assert.That((string?)run["version"]).IsNotNull();
        await Assert.That((int?)run["exit_code"]).IsEqualTo(0);
        await Assert.That((int?)run["scored"]).IsEqualTo(Harness.ParseReport(plainReport).Count);

        var config = t.Points("run.config").Single();
        await Assert.That((string?)config["effective_host"]).IsEqualTo("xunit");
        await Assert.That((int?)config["lanes"]).IsEqualTo(2);
        await Assert.That((int)config["cold_hard_kill_ms"]!).IsGreaterThan(0);

        await Assert.That(t.Phases()).Contains("build");
        await Assert.That(t.Phases()).Contains("coverage.first");
        await Assert.That(t.Phases()).Contains("coverage.second");
        await Assert.That(t.Phases()).Contains("warm");
        await Assert.That(t.Phases()).Contains("cold");
        await Assert.That(t.Phases()).Contains("report");

        // Build sub-phases, under --plain, which attaches no build logger of its own.
        await Assert.That(t.Spans("mutato.build.msbuild")).IsNotEmpty();
        await Assert.That(t.Spans("mutato.build.restore")).IsNotEmpty();
        var wrapper = t.Spans("mutato.build.wrapper").Single(w => (bool?)w["instrumented"] == true);
        await Assert.That((string?)wrapper["assembly"]).IsEqualTo("TraceIsolation.dll");
        await Assert.That((double)wrapper["mutants"]!).IsGreaterThan(0);
        await Assert.That((double?)wrapper["rewrite_ms"]).IsNotNull();

        var mutants = t.Spans("mutato.warm.mutant");
        var runs = t.Spans("mutato.warm.run");
        await Assert.That(mutants).IsNotEmpty();
        // A run in a worker of its own (the cold probe, a known killer, a snapshot re-check) belongs to no lane, and
        // neither does a clean replay (#568), which runs with no mutant active.
        await Assert.That(runs.All(r => ((int?)r["lane"] > 0) == (r["alone"] is null) && (int?)r["worker"] > 0
            && (int?)r["seq"] > 0)).IsTrue();
        await Assert.That(runs.All(r => (double?)r["run_ms"] > 0 && r["test_ms"] is not null)).IsTrue();
        var kill = runs.First(r => (int?)r["failed"] > 0);
        await Assert.That((string?)kill["killed_by"]).IsNotNull();
        await Assert.That(((string?)kill["message_hash"])!.Length).IsEqualTo(16);
        await Assert.That((int?)kill["passed"]).IsNotNull();

        var workers = t.Spans("mutato.worker");
        await Assert.That(workers.Any(w => (string?)w["reason"] == "coverage")).IsTrue();
        await Assert.That(workers.All(w => (string?)w["ended"] is not null && (double?)w["ready_ms"] > 0)).IsTrue();
        await Assert.That(workers.All(w => (string?)w["host"] == "xunit")).IsTrue();

        var cold = t.Spans("mutato.cold.mutant");
        await Assert.That(cold).IsNotEmpty();
        await Assert.That(cold.All(c => (string?)c["route"] is not null && (string?)c["status"] is not null)).IsTrue();
        await Assert.That(t.Spans("mutato.cold.admission").Count).IsEqualTo(cold.Count);
        // Every cold mutant the cold probe didn't kill in a fresh worker had at least one cold attempt.
        var attempts = t.Spans("mutato.cold.attempt");
        var probed = cold.Count(c => (string?)c["probe"] is "killed" or "killed alone");
        await Assert.That(attempts.Count).IsGreaterThanOrEqualTo(cold.Count - probed);
        foreach (var attempt in attempts)
        {
            await Assert.That((string?)attempt["runner"]).IsEqualTo("worker");
            await Assert.That((string?)attempt["tests_source"]).IsEqualTo("worker");
            await Assert.That((int)attempt["tests_run"]!).IsGreaterThan(0);
            await Assert.That((string?)attempt["exit_reason"]).IsNotNull();
        }

        // The verdict log is derived from the same spans, in the columns everything reads.
        var rows = File.ReadAllLines(verdictLog);
        await Assert.That(rows.Length).IsEqualTo(mutants.Count);
        foreach (var m in mutants)
        {
            var row = rows.Single(r => r.StartsWith((int)m["id"]! + "|", StringComparison.Ordinal)).Split('|');
            await Assert.That(row[1]).IsEqualTo((string?)m["status"]);
            await Assert.That(row[2]).IsEqualTo((string?)m["decision"]);
            await Assert.That(row[^2]).IsEqualTo(((int)m["budget_ms"]!).ToString());
            await Assert.That(row[^1]).IsEqualTo(((long)m["elapsed_ms"]!).ToString());
        }
    }

    [Test, NotInParallel("fixture:TraceIsolation")]
    public async Task A_bare_exec_cold_run_says_what_its_output_said()
    {
        var scratch = Harness.ScratchDir("run-trace-bare");
        var traceFile = Path.Combine(scratch, "trace.jsonl");

        // Probe off: it kills this fixture's cold mutants in fresh workers, before any reaches a bare exec.
        var (r, _) = RunIsolationFixture(scratch,
            new Dictionary<string, string> { ["MUTATO_TRACE"] = traceFile, ["MUTATO_COLD_PROBE"] = "0" },
            "--host", "mtp");

        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        var attempts = Trace.Read(traceFile).Spans("mutato.cold.attempt");
        await Assert.That(attempts).IsNotEmpty();
        await Assert.That(attempts.All(a => (string?)a["runner"] == "bare-exec")).IsTrue();
        // Either field, never neither: a count from the output, or the reason there isn't one.
        await Assert.That(attempts.All(a => a["tests_run"] is not null || a["tests_missing"] is not null)).IsTrue();
    }

    [Test, NotInParallel("fixture:HungTest")]
    public async Task A_hung_pass_names_its_test_and_how_long_since_anything_moved()
    {
        Harness.CleanFixture("HungTest");
        var scratch = Harness.ScratchDir("run-trace-hung");
        var traceFile = Path.Combine(scratch, "trace.jsonl");
        var fx = Harness.Fixture("HungTest");
        var r = Harness.Mutate("HungTest",
            new Dictionary<string, string>
            {
                ["HUNG_TEST_ON_RUN"] = "1",
                ["HUNG_TEST_PID_FILE"] = Path.Combine(scratch, "worker.pid"),
                ["MUTATO_INJECT_SILENCE_MS"] = "5000",
                ["MUTATO_TRACE"] = traceFile,
            },
            "--project", Path.Combine(fx, "HungTest/HungTest.csproj"),
            "--tests-project", Path.Combine(fx, "HungTest.Tests/HungTest.Tests.csproj"),
            "--workers", "2");

        await Assert.That(r.ExitCode).IsEqualTo(1).Because(r.Merged);
        var t = Trace.Read(traceFile);
        var pass = t.Spans("mutato.phase").Single(p => (string?)p["phase"] == "coverage.first");
        await Assert.That((bool?)pass["hung"]).IsTrue();
        await Assert.That((double)pass["since_last_progress_ms"]!).IsGreaterThanOrEqualTo(4000);
        await Assert.That((int)pass["still_running_total"]!).IsGreaterThan(0);
        await Assert.That((string?)pass["still_running"]).Contains("Awaits_forever_on_demand");
        await Assert.That(t.Points("running")).IsNotEmpty();
        await Assert.That(t.Spans("mutato.worker").Any(w => (string?)w["ended"] == "hung")).IsTrue();
    }

    [Test, NotInParallel("fixture:HungTest")]
    public async Task A_run_killed_outright_leaves_a_readable_trace_saying_what_was_in_flight()
    {
        Harness.CleanFixture("HungTest");
        var scratch = Harness.ScratchDir("run-trace-killed");
        var traceFile = Path.Combine(scratch, "trace.jsonl");
        var fx = Harness.Fixture("HungTest");
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = fx,
        };
        foreach (var a in new[]
        {
            "exec",
            Harness.MutateDll,
            "--project",
            Path.Combine(fx, "HungTest/HungTest.csproj"),
            "--tests-project",
            Path.Combine(fx, "HungTest.Tests/HungTest.Tests.csproj"),
            "--workers",
            "2",
            "--plain",
        })
        {
            psi.ArgumentList.Add(a);
        }

        psi.Environment["HUNG_TEST_ON_RUN"] = "1";
        psi.Environment["HUNG_TEST_PID_FILE"] = Path.Combine(scratch, "worker.pid");
        psi.Environment["MUTATO_TRACE"] = traceFile;
        using var p = Process.Start(psi)!;
        _ = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        try
        {
            // Hung for as long as we care to wait: the silence limit is the 300 s ceiling here.
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromMinutes(5)
                && !(File.Exists(traceFile) && Shared(traceFile).Contains("\"running\"", StringComparison.Ordinal)))
            {
                await Task.Delay(250);
            }
        }
        finally
        {
            p.Kill(entireProcessTree: true);
        }

        await p.WaitForExitAsync();
        var t = Trace.Read(traceFile);
        await Assert.That(t.Points("running")).IsNotEmpty();
        await Assert.That(t.Unterminated()).Contains("mutato.run");
        await Assert.That(t.Unterminated()).Contains("mutato.phase");
        await Assert.That(t.Unterminated()).Contains("mutato.worker");
    }

    private static string Shared(string file)
    {
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    /// <summary>The suite's tests only pass in parallel, so its baseline is red on the default in-process
    /// TUnit host, whose coverage pass runs one test at a time. The run stops there, on that host, and the
    /// trace names the failing test.</summary>
    [Test, NotInParallel("fixture:TUnitSerialRedBaseline")]
    public async Task A_red_baseline_names_its_failures_and_stays_on_its_host()
    {
        Harness.CleanFixture("TUnitSerialRedBaseline");
        var traceFile = Path.Combine(Harness.ScratchDir("run-trace-red-baseline"), "trace.jsonl");
        var fx = Harness.Fixture("TUnitSerialRedBaseline");
        var r = Harness.Mutate("TUnitSerialRedBaseline",
            new Dictionary<string, string> { ["MUTATO_TRACE"] = traceFile },
            "--project", Path.Combine(fx, "TUnitSerialRedBaseline/TUnitSerialRedBaseline.csproj"),
            "--tests-project", Path.Combine(fx, "TUnitSerialRedBaseline.Tests/TUnitSerialRedBaseline.Tests.csproj"),
            "--workers", "2");

        await Assert.That(r.Merged).Contains("baseline NOT green").Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(1);
        var t = Trace.Read(traceFile);
        await Assert.That(t.Points("host.fallback")).IsEmpty();

        var failure = t.Points("baseline.failure").First();
        await Assert.That((string?)failure["host"]).IsEqualTo("tunit-runner");
        await Assert.That((int?)failure["attempt"]).IsEqualTo(1);
        await Assert.That((string?)failure["pass"]).IsEqualTo("coverage.first");
        await Assert.That((string?)failure["failure"]).IsNotNull();
        await Assert.That(new[]
            {
                "Add_pins_sum_while_its_partner_runs",
                "Margin_stays_in_range_while_its_partner_runs"
            })
            .Contains(((string?)failure["test"])!);

        var passes = t.Spans("mutato.phase").Where(p => (string?)p["phase"] == "coverage.first").ToList();
        await Assert.That(passes.Select(p => (string?)p["host"])).IsEquivalentTo(new string?[] { "tunit-runner" });
    }
}
