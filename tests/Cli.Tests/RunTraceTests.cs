using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>The run trace's sinks. Serial, because <see cref="ActivitySource"/> listeners are process-wide
/// and the question here is what happens with and without one.</summary>
[NotInParallel("run-trace-listener")]
public class RunTraceTests
{
    private sealed class FailingStream : MemoryStream
    {
        public int FailAfter = int.MaxValue;
        private int writes;

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (++writes > FailAfter)
            {
                throw new IOException("disk full");
            }

            base.Write(buffer);
        }
    }

    private static List<JsonNode> Lines(MemoryStream s) =>
        Encoding.UTF8.GetString(s.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!).ToList();

    private static RunTraceListener Listen(Stream? trace, TextWriter? verdicts = null, TextWriter? errors = null) =>
        new(trace, verdicts, errors ?? TextWriter.Null);

    private static Mutant Sample(int id = 7) => new()
    {
        Id = id,
        DeclaringType = "T",
        MethodName = "M",
        Operator = "Comparison",
        Symbol = "<|\"weird\"\n <=",
        Replacement = "<=",
        Source = new SourceInfo("Foo.cs", 12, 3, 12, 9, "x < y"),
    };

    /// <summary>Only what hangs off a parent can be checked here: TUnit's engine listens to every source in
    /// this process, so <c>RunTrace.Run</c> can't be seen returning null. That's the very listener a test
    /// process must not show our activities to, and why they stay in the orchestrator.</summary>
    [Test]
    public async Task Nothing_is_created_or_evaluated_under_no_parent()
    {
        await Assert.That(RunTrace.Phase(null, "warm")).IsNull();
        await Assert.That(
            RunTrace.ColdMutant(null, Sample(), _ => throw new InvalidOperationException("evaluated"))).IsNull();
        await Assert.That(RunTrace.ColdAdmission(null)).IsNull();
        await Assert.That(RunTrace.ColdAttempt(null, 1, false, false)).IsNull();
        await Assert.That(RunTrace.ObservePass(null, TimeProvider.System)).IsNull();
        RunTrace.Event(null, "anything");
        RunTrace.EndWarmRun(null, null);
    }

    [Test]
    public async Task A_span_is_written_when_it_starts_and_again_when_it_stops()
    {
        var sink = new MemoryStream();
        using (Listen(sink))
        {
            var ambient = Activity.Current;
            var run = RunTrace.Run("auto", 8, 16, 10, null);
            await Assert.That(Activity.Current).IsSameReferenceAs(ambient);
            var before = Lines(sink);
            await Assert.That((string?)before[0]["ev"]).IsEqualTo("trace");
            await Assert.That((int?)before[0]["schema"]).IsEqualTo(RunTraceListener.SchemaVersion);
            // Already on its way to the file: a run killed now still says it was running.
            await Assert.That((string?)before[1]["ev"]).IsEqualTo("start");
            await Assert.That((string?)before[1]["name"]).IsEqualTo(RunTrace.RunName);
            await Assert.That((int?)before[1]["tags"]!["lanes"]).IsEqualTo(8);

            var phase = RunTrace.Phase(run, "warm");
            phase!.SetTag("note", "x");
            phase.Stop();
            run!.Stop();

            var lines = Lines(sink);
            var start = lines[2];
            var stop = lines[3];
            await Assert.That((string?)start["parent"]).IsEqualTo(run.SpanId.ToString());
            await Assert.That((string?)stop["ev"]).IsEqualTo("stop");
            await Assert.That((string?)stop["span"]).IsEqualTo((string?)start["span"]);
            await Assert.That((double)stop["dur_ms"]!).IsGreaterThanOrEqualTo(0);
            await Assert.That((string?)stop["tags"]!["note"]).IsEqualTo("x");
        }
    }

    [Test]
    public async Task A_moment_is_one_line_under_its_parent()
    {
        var sink = new MemoryStream();
        using (Listen(sink))
        {
            var run = RunTrace.Run(null, 1, 1, 1, null);
            RunTrace.Event(run, "heartbeat", RunTrace.Field("line", "running... | active: T"));
            run!.Stop();
        }

        var point = Lines(sink).Single(l => (string?)l["ev"] == "point");
        await Assert.That((string?)point["name"]).IsEqualTo("heartbeat");
        await Assert.That((string?)point["tags"]!["line"]).IsEqualTo("running... | active: T");
        await Assert.That(point["parent"]).IsNotNull();
    }

    [Test]
    public async Task Any_text_stays_one_parseable_line()
    {
        var sink = new MemoryStream();
        var nasty = "a|b\tc\nd\"e\\f <é> 😀 lone:\ud83d end";
        using (Listen(sink))
        {
            RunTrace.Run(nasty, 1, 1, 1, new string('x', RunTrace.MaxTagChars + 50))!.Stop();
        }

        var text = Encoding.UTF8.GetString(sink.ToArray()).TrimEnd('\n').Split('\n');
        await Assert.That(text.Length).IsEqualTo(3);
        var tags = JsonNode.Parse(text[1])!["tags"]!;
        await Assert.That((string?)tags["requested_host"]).StartsWith("a|b\tc\nd\"e\\f <é> 😀 lone:");
        await Assert.That(((string?)tags["filter"])!.Length).IsEqualTo(RunTrace.MaxTagChars + 1);
    }

    [Test]
    public async Task A_sink_that_fails_says_so_once_and_the_run_carries_on()
    {
        var sink = new FailingStream();
        var errors = new StringWriter();
        using (Listen(sink, errors: errors))
        {
            sink.FailAfter = 0;
            var run = RunTrace.Run(null, 1, 1, 1, null);
            RunTrace.Phase(run, "warm")!.Stop();
            run!.Stop();
        }

        await Assert.That(errors.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length).IsEqualTo(1);
        await Assert.That(errors.ToString()).Contains("disk full");
    }

    private static string VerdictRow(string sweep, MutantStatus status, string decision)
    {
        var log = new StringWriter();
        using (Listen(null, log))
        {
            var m = RunTrace.WarmMutant(null, Sample(), 3, sweep, 1500, 800, 25, 2, 340.0);
            RunTrace.WarmVerdict(m, status, decision, 1, 2, 56, "warm lane", requeued: false);
        }

        return log.ToString().TrimEnd();
    }

    /// <summary>Everything that reads this log splits on these columns, in this order.</summary>
    [Test]
    public async Task The_verdict_log_row_keeps_its_columns()
    {
        var location = Sample().Location;
        await Assert.That(VerdictRow(SweepTags.Scoring, MutantStatus.Killed, "res"))
            .IsEqualTo($"7|Killed|res|1|2|Comparison|{location}|<|\"weird\"\n <=|25|1500|56");
        await Assert.That(VerdictRow(SweepTags.Audit, MutantStatus.Survived, "coop-timeout"))
            .IsEqualTo($"7|Survived|audit:coop-timeout|1|2|Comparison|{location}|<|\"weird\"\n <=|25|1500|56");
        await Assert.That(VerdictRow(SweepTags.Snapshot, MutantStatus.Pending, "warm-first"))
            .IsEqualTo($"7|Pending|snapshot:warm-first|1|2|Comparison|{location}|<|\"weird\"\n <=|25|1500|56");
    }

    [Test]
    public async Task A_mutant_given_up_on_has_no_verdict_row()
    {
        var log = new StringWriter();
        using (Listen(null, log))
        {
            RunTrace.WarmMutant(null, Sample(), 3, SweepTags.Scoring, 1500, 800, 25, 2, 340.0)!.Stop();
        }

        await Assert.That(log.ToString()).IsEmpty();
    }

    [Test]
    public async Task Only_the_verdict_log_keeps_only_warm_mutants()
    {
        await Assert.That(RunTraceListener.Keeps(tracing: false, RunTrace.WarmMutantName)).IsTrue();
        await Assert.That(RunTraceListener.Keeps(tracing: false, RunTrace.RunName)).IsFalse();
        await Assert.That(RunTraceListener.Keeps(tracing: false, RunTrace.WarmRunName)).IsFalse();
        await Assert.That(RunTraceListener.Keeps(tracing: true, RunTrace.WarmRunName)).IsTrue();
    }

    [Test]
    public async Task A_pass_observer_records_what_the_reader_passed_over()
    {
        var sink = new MemoryStream();
        using (Listen(sink))
        {
            var run = RunTrace.Run(null, 1, 1, 1, null);
            var phase = RunTrace.Phase(run, "coverage.first");
            var time = new FakeTimeProvider();
            var observer = RunTrace.ObservePass(phase, time)!;
            observer.Line("PRG 3");
            observer.Line("PRG 4"); // inside the sampling window: no second event
            time.Advance(TimeSpan.FromSeconds(5));
            observer.Line("PRG 5");
            observer.Line(RunningNotice.Format(["Hangs"]));
            observer.Line("running... | active: Hangs");
            observer.Line("chatter");
            time.Advance(TimeSpan.FromSeconds(2));
            observer.Finish(new SuitePassEnd<CoverageResult>(null, Hung: true, new RunningNotice(1, ["Hangs"])),
                TimeSpan.FromSeconds(300), null, null, Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".fail"), "mtp", 1);
            run!.Stop();
        }

        var lines = Lines(sink);
        var names = lines.Where(l => (string?)l["ev"] == "point").Select(l => (string?)l["name"]).ToList();
        await Assert.That(names).IsEquivalentTo(new string?[] { "progress", "progress", "running", "heartbeat" });
        var stop = lines.First(l => (string?)l["ev"] == "stop" && l["tags"]!["phase"] is not null)["tags"]!;
        await Assert.That((bool?)stop["hung"]).IsTrue();
        await Assert.That((int?)stop["last_progress_done"]).IsEqualTo(5);
        await Assert.That((long?)stop["since_last_progress_ms"]).IsEqualTo(2000);
        await Assert.That((string?)stop["still_running"]).IsEqualTo("Hangs");
        await Assert.That((string?)stop["last_heartbeat"]).IsEqualTo("running... | active: Hangs");
    }

    [Test]
    [Arguments("Some.Test — Boom: nope", "Some.Test")]
    [Arguments("Class.Test(1): detail: more", "Class.Test(1)")]
    [Arguments("no separators", null)]
    public async Task A_failure_line_names_its_test(string line, string? test) =>
        await Assert.That(RunTrace.FailedTestIn(line)).IsEqualTo(test);

    [Test]
    public async Task A_finished_bare_exec_gives_its_counts()
    {
        var o = ColdOutput.Parse("""

               TUnit v1.66.27.0 | 64-bit

            Test run summary: Passed! - /x/Kevlar.Tests.dll (net10.0|x64)
              total: 1402
              failed: 0
              succeeded: 1400
              skipped: 2
              duration: 16s 001ms
            """);
        await Assert.That(o.Total).IsEqualTo(1402);
        await Assert.That(o.Failed).IsEqualTo(0);
        await Assert.That(o.Succeeded).IsEqualTo(1400);
        await Assert.That(o.Skipped).IsEqualTo(2);
        await Assert.That(o.Executed).IsEqualTo(1400);
        await Assert.That(o.StoppedByFailFast).IsFalse();
    }

    /// <summary>The shape --fail-fast leaves on TUnit 1.66: the failing test named, and no summary.</summary>
    [Test]
    public async Task A_fail_fast_bare_exec_names_its_test_and_gives_no_count()
    {
        var o = ColdOutput.Parse("""
            failed Hedge_Attempts_Isolate (120ms)
              Assert failed
            failed Later_Test (1s 3ms)
            Unhandled exception occurred. Triggering fail-fast cancellation.
            Test execution stopped due to fail-fast.
            """);
        await Assert.That(o.Total).IsNull();
        await Assert.That(o.FirstFailed).IsEqualTo("Hedge_Attempts_Isolate");
        await Assert.That(o.StoppedByFailFast).IsTrue();
    }

    /// <summary>The same shape in colour, as the platform prints it in CI.</summary>
    [Test]
    public async Task A_coloured_failing_bare_exec_names_its_test()
    {
        var o = ColdOutput.Parse(
            "\e[31mfailed\e[m Max_is_pinned \e[90m(10ms)\e[m\n"
            + "\e[m\e[31mTest execution stopped due to fail-fast.\n"
            + "\e[m\e[90mrunning... | active: Hung_Test\e[m\n");
        await Assert.That(o.FirstFailed).IsEqualTo("Max_is_pinned");
        await Assert.That(o.StoppedByFailFast).IsTrue();
        await Assert.That(o.LastActive).IsEqualTo("running... | active: Hung_Test");
    }

    [Test]
    public async Task A_killed_bare_exec_gives_its_last_heartbeat()
    {
        var o = ColdOutput.Parse("running... | active: Slow\nrunning... | active: Hung_Test\n");
        await Assert.That(o.Total).IsNull();
        await Assert.That(o.LastActive).IsEqualTo("running... | active: Hung_Test");
    }

    /// <summary>A suite can print anything, and reading it must never fail a run.</summary>
    [Test]
    [Arguments("failed ")]
    [Arguments("failed   \n")]
    [Arguments("failed\n  total:\n  total: x")]
    [Arguments("Test run summary:\n  total: 99999999999999")]
    public async Task Output_that_only_looks_like_a_summary_is_ignored(string stdout)
    {
        var o = ColdOutput.Parse(stdout);
        await Assert.That(o.Total).IsNull();
        await Assert.That(o.FirstFailed).IsNull();
    }

    /// <summary>On a full disk the flush that failed mid-run fails again on close.</summary>
    [Test]
    public async Task A_sink_that_also_fails_to_close_does_not_fail_the_run()
    {
        var sink = new ThrowsOnClose();
        var listener = Listen(sink);
        listener.Dispose();
        await Assert.That(sink.Closed).IsTrue();
    }

    private sealed class ThrowsOnClose : MemoryStream
    {
        public bool Closed;

        protected override void Dispose(bool disposing)
        {
            Closed = true;
            throw new IOException("disk full");
        }
    }

    [Test]
    public async Task A_message_hash_is_stable_and_sees_past_the_cap()
    {
        var head = new string('m', WorkerProtocol.MaxDetailChars);
        await Assert.That(WorkerProtocol.MessageHash(head + "a")).IsNotEqualTo(WorkerProtocol.MessageHash(head + "b"));
        // Pinned: a trace compared across runs, or across builds, must agree on what a message hashes to.
        await Assert.That(WorkerProtocol.MessageHash("boom")).IsEqualTo("cd2fd39bc6b0130a");
    }

    [Test]
    [Arguments("MUTATO_TRACE")]
    [Arguments("MUTATO_VERDICT_LOG")]
    [Arguments("MUTATO_TRACE_BUILD_DIR")]
    public async Task A_test_process_never_inherits_a_trace_variable(string name)
    {
        var psi = new ProcessStartInfo("dotnet");
        psi.Environment[name] = "/tmp/x";
        TestHostEnv.Scrub(psi);
        await Assert.That(psi.Environment.ContainsKey(name)).IsFalse();
    }
}
