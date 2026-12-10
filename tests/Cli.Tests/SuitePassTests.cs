using Microsoft.Extensions.Time.Testing;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>How the coverage passes tell a hung suite from a slow one.</summary>
public class SuitePassTests
{
    /// <summary>A worker's stdout: each line once <paramref name="clock"/> has moved on by its delay, then either EOF
    /// or nothing ever again.</summary>
    private sealed class ScriptedOutput(
        FakeTimeProvider clock, IEnumerable<(int DelayMs, string Line)> lines, bool thenHang) : TextReader
    {
        private readonly IEnumerator<(int DelayMs, string Line)> script = lines.GetEnumerator();

        public override Task<string?> ReadLineAsync()
        {
            if (script.MoveNext())
            {
                clock.Advance(TimeSpan.FromMilliseconds(script.Current.DelayMs));
                return Task.FromResult<string?>(script.Current.Line);
            }

            return thenHang ? new TaskCompletionSource<string?>().Task : Task.FromResult<string?>(null);
        }
    }

    /// <summary>A fake clock that says when something starts waiting on it.</summary>
    private sealed class WaitedOnClock : FakeTimeProvider
    {
        public SemaphoreSlim Waits
        {
            get;
        } = new(0);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Waits.Release();
            return timer;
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
        var clock = new FakeTimeProvider();
        var heartbeat = new ScriptedOutput(clock,
            Forever(10, "running... 22 completed, 0 failed | active: Awaits_forever_on_demand"), thenHang: false);

        var end = await SuitePassReader
            .ReadAsync(heartbeat, CoverageResult.Parse, TimeSpan.FromMilliseconds(300), clock)
            .WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(end.Hung).IsTrue();
        await Assert.That(end.Reply).IsNull();
    }

    [Test]
    public async Task A_finished_test_re_arms_the_limit()
    {
        // Ten tests 300 ms apart outlast the 2 s limit in all, but no gap comes near it.
        var clock = new WaitedOnClock();
        var started = clock.GetTimestamp();
        var progress = new List<int>();
        var output = new ScriptedOutput(clock,
            Enumerable.Range(1, 10).Select(n => (300, $"PRG {n}")), thenHang: true);

        var reading = SuitePassReader.ReadAsync(
            output, CoverageResult.Parse, TimeSpan.FromSeconds(2), clock, progress.Add);
        await clock.Waits.WaitAsync(TimeSpan.FromSeconds(30));
        clock.Advance(TimeSpan.FromMilliseconds(1_999));
        await Assert.That(reading.IsCompleted).IsFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var end = await reading.WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(end.Hung).IsTrue();
        await Assert.That(progress).Count().IsEqualTo(10);
        await Assert.That(clock.GetElapsedTime(started)).IsEqualTo(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task A_dead_worker_is_not_a_hang()
    {
        var end = await SuitePassReader.ReadAsync(
            new StringReader("PRG 1"), CoverageResult.Parse, TimeSpan.FromSeconds(30), new FakeTimeProvider());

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
            stdout, CoverageResult.Parse, TimeSpan.FromSeconds(30), new FakeTimeProvider(), onQuirk: quirks.Add,
            onBind: binds.Add);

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
    [Arguments(40, 120)]
    [Arguments(90, 270)]
    [Arguments(600, 300)] // the first pass's own limit stays the ceiling
    public async Task The_second_pass_limit_scales_from_the_first_pass(double wallSec, int expectedSec) =>
        await Assert.That(SuiteSilence.Scale(TimeSpan.FromSeconds(wallSec)).TotalSeconds).IsEqualTo(expectedSec);

    [Test]
    public async Task The_reporter_speaks_only_once_tests_stop_finishing_and_only_on_a_change()
    {
        var ipc = new StringWriter();
        var clock = new FakeTimeProvider();
        using var reporter = new RunningReporter(ipc, clock);

        reporter.Started("a1b2c3", "A");
        reporter.Started("d4e5f6", "B");
        clock.Advance(TimeSpan.FromMilliseconds(600));
        reporter.Finished("d4e5f6");
        clock.Advance(TimeSpan.FromMilliseconds(400));
        await Assert.That(ipc.ToString()).IsEmpty(); // moving: B finished 400 ms before the tick

        clock.Advance(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(Lines(ipc)).IsEquivalentTo(new[] { "RUNNING 1\tA" }); // once, not per tick

        reporter.Finished("a1b2c3");
        clock.Advance(TimeSpan.FromSeconds(1));
        // The list empties rather than going stale: a hang between tests must not blame this one.
        await Assert.That(Lines(ipc)).IsEquivalentTo(new[] { "RUNNING 1\tA", "RUNNING 0" });
    }

    [Test]
    public async Task A_disposed_reporter_writes_nothing()
    {
        // COVERED follows the dispose on the same pipe, and RECHECK's reader comes next: a late tick
        // would blame a first-pass test for a second-pass hang.
        var ipc = new StringWriter();
        var clock = new FakeTimeProvider();
        var reporter = new RunningReporter(ipc, clock);
        reporter.Started("a1b2c3", "A");

        reporter.Dispose();
        clock.Advance(TimeSpan.FromSeconds(5));

        await Assert.That(ipc.ToString()).IsEmpty();
    }

    private static string[] Lines(StringWriter w) =>
        w.ToString().Split(w.NewLine, StringSplitOptions.RemoveEmptyEntries);
}
