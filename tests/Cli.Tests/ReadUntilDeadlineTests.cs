using Microsoft.Extensions.Time.Testing;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// What a read's timeout bounds. By default it is a silence limit, re-armed by every line; a worker's startup wait
/// passes <c>overall</c>, so a worker that keeps printing through a stalled discovery still runs out of time, and a
/// fresh-worker try's start bound holds.
/// </summary>
public class ReadUntilDeadlineTests
{
    /// <summary>Prints a line every <paramref name="everyMs"/> of <paramref name="time"/>, then <paramref name="last"/>
    /// after <paramref name="lines"/> of them; with no <paramref name="last"/>, nothing more ever.</summary>
    private sealed class ChattyReader(
        FakeTimeProvider time,
        int everyMs,
        int lines = int.MaxValue,
        string? last = null) : TextReader
    {
        private int n;

        public override Task<string?> ReadLineAsync()
        {
            if (n >= lines && last is null)
            {
                return new TaskCompletionSource<string?>().Task;
            }

            time.Advance(TimeSpan.FromMilliseconds(everyMs));
            return Task.FromResult(++n <= lines ? $"chatter {n}" : last);
        }
    }

    [Test]
    public async Task An_overall_bound_runs_out_however_much_the_worker_prints()
    {
        // As a silence limit, 300 ms never runs out against a line every 20 ms, and the read never returns.
        var time = new FakeTimeProvider();
        var reader = new ChattyReader(time, everyMs: 20);
        var line = await Worker.ReadUntil(reader, "READY", 300, time, overall: true)
            .WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(line).IsNull();
        await Assert.That(time.GetUtcNow() - time.Start).IsEqualTo(TimeSpan.FromMilliseconds(300));
    }

    [Test]
    public async Task A_silence_limit_is_re_armed_by_every_line()
    {
        // 75 lines 20 ms apart is 1.5 s in all, past the 1 s limit, but no gap comes near it.
        var time = new FakeTimeProvider();
        var line = await Worker.ReadUntil(new ChattyReader(time, everyMs: 20, lines: 75, last: "READY"), "READY", 1_000,
            time).WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(line).IsEqualTo("READY");
    }

    [Test]
    public async Task A_silence_limit_runs_out_once_the_worker_goes_quiet()
    {
        var time = new SteppedClock();
        var read = Worker.ReadUntil(new ChattyReader(time, everyMs: 20, lines: 3), "READY", 1_000, time);
        // A line already there needs no timer: the one wait is on the silence after them.
        await time.NextWaitAsync();
        await Assert.That(time.Waits).IsEqualTo(1);

        time.Advance(TimeSpan.FromMilliseconds(999));
        await Assert.That(read.IsCompleted).IsFalse();

        time.Advance(TimeSpan.FromMilliseconds(1));
        await Assert.That(await read.WaitAsync(TimeSpan.FromSeconds(30))).IsNull();
    }

    [Test]
    public async Task An_overall_bound_still_gets_a_reply_that_comes_in_time()
    {
        var time = new FakeTimeProvider();
        var line = await Worker.ReadUntil(new ChattyReader(time, everyMs: 10, lines: 3, last: "READY"), "READY", 5_000,
            time, overall: true).WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(line).IsEqualTo("READY");
    }
}
