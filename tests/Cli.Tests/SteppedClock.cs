using Microsoft.Extensions.Time.Testing;

namespace Cli.Tests;

/// <summary>A fake clock that says when the code under test starts waiting on it, so a test moves time on exactly
/// when the code waits, instead of sleeping and hoping the code got there.</summary>
internal sealed class SteppedClock : FakeTimeProvider
{
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim waiting = new(0);
    private int waits;

    /// <summary>How many timed waits the code has started on this clock.</summary>
    public int Waits => Volatile.Read(ref waits);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        if (dueTime != Timeout.InfiniteTimeSpan)
        {
            Interlocked.Increment(ref waits);
            waiting.Release();
        }

        return timer;
    }

    /// <summary>Returns once the code has started its next timed wait. Fails, rather than hangs, if it never does.
    /// </summary>
    public async Task NextWaitAsync()
    {
        if (!await waiting.WaitAsync(Hang))
        {
            throw new TimeoutException("the code never waited on the clock");
        }
    }

    /// <summary>Moves the clock on by <paramref name="step"/> each time the code waits, until <paramref name="work"/>
    /// is done.</summary>
    public async Task<T> Drive<T>(Task<T> work, TimeSpan step)
    {
        while (true)
        {
            using var stop = new CancellationTokenSource();
            var next = waiting.WaitAsync(Hang, stop.Token);
            if (await Task.WhenAny(next, work) == work)
            {
                // The wait for the code's next wait mustn't outlive this call, or it would take that wait's signal.
                stop.Cancel();
                if (await next.ContinueWith(t => t.IsCompletedSuccessfully && t.Result, TaskScheduler.Default))
                {
                    waiting.Release();
                }

                return await work;
            }

            if (!await next)
            {
                throw new TimeoutException("the code never waited on the clock, nor finished");
            }

            Advance(step);
        }
    }
}
