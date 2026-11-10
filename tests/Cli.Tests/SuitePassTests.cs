using System.Diagnostics;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>How the coverage passes tell a hung suite from a slow one (#492).</summary>
public class SuitePassTests
{
    /// <summary>A worker's stdout: each line after its delay, then either EOF or nothing ever again.</summary>
    private sealed class ScriptedOutput(IEnumerable<(int DelayMs, string Line)> lines, bool thenHang) : TextReader
    {
        private readonly IEnumerator<(int DelayMs, string Line)> script = lines.GetEnumerator();

        public override async Task<string?> ReadLineAsync()
        {
            if (script.MoveNext())
            {
                await Task.Delay(script.Current.DelayMs);
                return script.Current.Line;
            }

            if (thenHang)
            {
                await new TaskCompletionSource().Task;
            }

            return null;
        }
    }

    private static IEnumerable<(int, string)> Forever(int delayMs, string line)
    {
        while (true)
        {
            yield return (delayMs, line);
        }
    }

    [Test]
    public async Task Output_that_is_not_a_finished_test_does_not_hold_off_the_limit()
    {
        // What MTP really does while a test hangs, on the pipe mutato reads as its protocol.
        var heartbeat = new ScriptedOutput(
            Forever(10, "running... 22 completed, 0 failed | active: Awaits_forever_on_demand"), thenHang: false);

        var end = await SuitePassReader
            .ReadAsync(heartbeat, CoverageResult.Parse, TimeSpan.FromMilliseconds(300))
            .WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(end.Hung).IsTrue();
        await Assert.That(end.Reply).IsNull();
    }

    // Not in parallel: it counts lines a scripted output paces 300 ms apart against a 2 s limit, and with the suite's
    // Roslyn-compiling tests running beside it, a starved thread pool delivered none of them in time.
    [Test, NotInParallel]
    public async Task A_finished_test_re_arms_the_limit()
    {
        var progress = new List<int>();
        var output = new ScriptedOutput(
            Enumerable.Range(1, 10).Select(n => (300, $"PRG {n}")), thenHang: true);
        var sw = Stopwatch.StartNew();

        var end = await SuitePassReader.ReadAsync(
            output, CoverageResult.Parse, TimeSpan.FromSeconds(2), progress.Add);

        await Assert.That(end.Hung).IsTrue();
        await Assert.That(progress).Count().IsEqualTo(10);
        await Assert.That(sw.ElapsedMilliseconds).IsGreaterThanOrEqualTo(4_500);
    }

    [Test]
    public async Task A_dead_worker_is_not_a_hang()
    {
        var end = await SuitePassReader.ReadAsync(
            new StringReader("PRG 1"), CoverageResult.Parse, TimeSpan.FromSeconds(30));

        await Assert.That(end.Hung).IsFalse();
        await Assert.That(end.Reply).IsNull();
    }

    [Test]
    public async Task The_reply_ends_the_pass_and_notices_on_the_way_are_routed()
    {
        var quirks = new List<QuirkNotice>();
        var binds = new List<BindNotice>();
        var stdout = new StringReader(string.Join('\n',
            "stray framework line",
            "RUNNING 1\tSome.Test",
            "BIND 1000 FSharp.Core, Version=11.0.0.0",
            "QUIRK verify applied relaxed",
            "COVERED 5 10 0"));

        var end = await SuitePassReader.ReadAsync(
            stdout, CoverageResult.Parse, TimeSpan.FromSeconds(30), onQuirk: quirks.Add, onBind: binds.Add);

        await Assert.That(end.Reply).IsEqualTo(new CoverageResult(5, 10, 0));
        await Assert.That(end.Running!.Names).IsEquivalentTo(new[] { "Some.Test" });
        await Assert.That(quirks).Count().IsEqualTo(1);
        await Assert.That(binds).Count().IsEqualTo(1);
    }

    [Test]
    public async Task The_hang_is_described_by_the_tests_left_running()
    {
        var names = Enumerable.Range(1, 7).Select(n => $"Test {n}").ToList();
        var seven = RunningNotice.Parse(RunningNotice.Format(names));
        var none = RunningNotice.Parse(RunningNotice.Format([]));
        var limit = TimeSpan.FromSeconds(60);

        await Assert.That(SuiteSilence.Describe(limit, seven))
            .IsEqualTo("no test finished for 60s; still running: Test 1, Test 2, Test 3, Test 4, Test 5 and 2 more");
        await Assert.That(SuiteSilence.Describe(limit, none)).IsEqualTo("no test finished for 60s");
        await Assert.That(SuiteSilence.Describe(limit, null)).IsEqualTo("no test finished for 60s");
    }

    [Test]
    public async Task A_malformed_running_line_is_not_a_notice()
    {
        await Assert.That(RunningNotice.Parse("RUNNING x")).IsNull();
        await Assert.That(RunningNotice.Parse("RUNNING -1")).IsNull();
        await Assert.That(RunningNotice.Parse("RUNNINGS 1")).IsNull();
        await Assert.That(RunningNotice.Parse(null)).IsNull();
    }

    [Test]
    [Arguments(0.05, 60)] // the fixture: no suite is so quick that a minute is a false alarm
    [Arguments(40, 120)] // Kevlar
    [Arguments(90, 270)]
    [Arguments(600, 300)] // the first pass's own limit stays the ceiling
    public async Task The_second_pass_limit_scales_from_the_first_pass(double wallSec, int expectedSec) =>
        await Assert.That(SuiteSilence.Scale(TimeSpan.FromSeconds(wallSec)).TotalSeconds).IsEqualTo(expectedSec);

    [Test]
    public async Task The_reporter_speaks_only_once_tests_stop_finishing_and_only_on_a_change()
    {
        var ipc = new StringWriter();
        using var reporter = new RunningReporter(ipc, startTimer: false);
        var now = Environment.TickCount64;

        reporter.Started("a1b2c3", "A");
        reporter.Tick(now);
        await Assert.That(ipc.ToString()).IsEmpty(); // moving

        reporter.Tick(now + 5_000);
        reporter.Tick(now + 6_000);
        await Assert.That(Lines(ipc)).IsEquivalentTo(new[] { "RUNNING 1\tA" }); // once, not per tick

        reporter.Finished("a1b2c3");
        reporter.Tick(Environment.TickCount64 + 5_000);
        // The list empties rather than going stale: a hang between tests must not blame this one.
        await Assert.That(Lines(ipc)).IsEquivalentTo(new[] { "RUNNING 1\tA", "RUNNING 0" });
    }

    [Test]
    public async Task A_disposed_reporter_writes_nothing()
    {
        // COVERED follows the dispose on the same pipe, and RECHECK's reader comes next: a late tick
        // would blame a first-pass test for a second-pass hang.
        var ipc = new StringWriter();
        var reporter = new RunningReporter(ipc, startTimer: false);
        reporter.Started("a1b2c3", "A");

        reporter.Dispose();
        reporter.Tick(Environment.TickCount64 + 5_000);

        await Assert.That(ipc.ToString()).IsEmpty();
    }

    private static string[] Lines(StringWriter w) =>
        w.ToString().Split(w.NewLine, StringSplitOptions.RemoveEmptyEntries);
}
