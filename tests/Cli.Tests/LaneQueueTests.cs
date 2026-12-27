using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Mutato;
using Mutato.Cli.Sweep;
using TUnit.Assertions.Enums;

namespace Cli.Tests;

/// <summary>
/// Two starting lanes and a third that growth added beside them. Lane 3's first mutant hangs until each test lets its
/// timeout settle, and that timeout is put back once to be read again, as the warm sweep requeues a timeout.
/// </summary>
public class LaneQueueTests
{
    private sealed class Sweep
    {
        private readonly TaskCompletionSource hanging = new();
        private readonly TaskCompletionSource timedOut = new();

        public LaneQueue<int> Queue
        {
            get;
        } = new([1, 2, 3, 4, 5]) { Allowed = 3 };

        public ConcurrentQueue<(int Lane, int Mutant)> Reads
        {
            get;
        } = new();

        public int LanesStarted;

        public Task Hanging => hanging.Task;

        public void TimeOut() => timedOut.SetResult();

        public Task<bool> Lane(int number)
        {
            Interlocked.Increment(ref LanesStarted);
            return Queue.ReadAsync(number, () => true, async m =>
            {
                Reads.Enqueue((number, m));
                if (number == 3 && Reads.Count(r => r.Mutant == m) == 1)
                {
                    hanging.SetResult();
                    await timedOut.Task;
                    Queue.Enqueue(m);
                }

                return true;
            });
        }

        public int ReadsOf(int mutant) => Reads.Count(r => r.Mutant == mutant);
    }

    /// <summary>Memory lowers the count back to 2 while lane 3's mutant hangs, and lanes 1 and 2 drain the queue and
    /// end. Lane 3 may not take the timeout it puts back, so no running lane is left to read it.</summary>
    [Test]
    public async Task A_timeout_put_back_by_a_lane_above_the_count_is_still_read()
    {
        var sweep = new Sweep();
        var grown = sweep.Lane(3);
        await sweep.Hanging;
        sweep.Queue.Allowed = 2;
        Task[] starting = [sweep.Lane(1), sweep.Lane(2)];
        await Task.WhenAll(starting);
        sweep.TimeOut();

        await sweep.Queue.RunAsync([.. starting, grown], sweep.Lane, () => true);

        await Assert.That(sweep.ReadsOf(1)).IsEqualTo(2);
        await Assert.That(sweep.Queue.IsEmpty).IsTrue();
        await Assert.That(Enumerable.Range(2, 4).All(m => sweep.ReadsOf(m) == 1)).IsTrue();
    }

    /// <summary>On an abort what is left stays unread, and so unscored.</summary>
    [Test]
    public async Task Nothing_left_is_read_once_the_run_may_not_go_on()
    {
        var sweep = new Sweep();
        var grown = sweep.Lane(3);
        await sweep.Hanging;
        sweep.Queue.Allowed = 2;
        Task[] starting = [sweep.Lane(1), sweep.Lane(2)];
        await Task.WhenAll(starting);
        sweep.TimeOut();

        await sweep.Queue.RunAsync([.. starting, grown], sweep.Lane, () => false);

        await Assert.That(sweep.ReadsOf(1)).IsEqualTo(1);
        await Assert.That(sweep.Queue.Untaken).IsEquivalentTo([1]);
        await Assert.That(sweep.LanesStarted).IsEqualTo(3);
    }

    /// <summary>Without the shrink, lane 3 reads its timeout again itself, and no other lane starts.</summary>
    [Test]
    public async Task A_lane_still_allowed_reads_its_own_timeout_again()
    {
        var sweep = new Sweep();
        var grown = sweep.Lane(3);
        await sweep.Hanging;
        Task[] starting = [sweep.Lane(1), sweep.Lane(2)];
        await Task.WhenAll(starting);
        sweep.TimeOut();

        await sweep.Queue.RunAsync([.. starting, grown], sweep.Lane, () => true);

        await Assert.That(sweep.Reads.Count(r => r is { Lane: 3, Mutant: 1 })).IsEqualTo(2);
        await Assert.That(sweep.Queue.IsEmpty).IsTrue();
        await Assert.That(sweep.LanesStarted).IsEqualTo(3);
    }

    [Test]
    public async Task A_fresh_lane_prefers_fresh_items_while_a_warm_lane_takes_regular_items_first()
    {
        var queue = new LaneQueue<int>([10, 20], preferFresh: [1, 2]) { Allowed = 2 };
        var freshTaken = new List<int>();
        var warmTaken = new List<int>();

        // Fresh lane takes one item from the fresh queue.
        await queue.ReadAsync(1, () => true, m =>
        {
            freshTaken.Add(m);
            return Task.FromResult(false);
        }, preferFreshItem: () => true);

        // Warm lane takes one item from the regular queue.
        await queue.ReadAsync(2, () => true, m =>
        {
            warmTaken.Add(m);
            return Task.FromResult(false);
        }, preferFreshItem: () => false);

        await Assert.That(freshTaken).IsEquivalentTo([1]);
        await Assert.That(warmTaken).IsEquivalentTo([10]);
        await Assert.That(queue.IsEmpty).IsFalse();
        await Assert.That(queue.Untaken).IsEquivalentTo([2, 20]);

        // Warm lane drains the remaining regular item first, then drains the remaining fresh item.
        await queue.ReadAsync(2, () => true, m =>
        {
            warmTaken.Add(m);
            return Task.FromResult(true);
        }, preferFreshItem: () => false);

        await Assert.That(warmTaken).IsEquivalentTo([10, 20, 2], CollectionOrdering.Matching);
        await Assert.That(queue.IsEmpty).IsTrue();
        await Assert.That(queue.Untaken).IsEmpty();
    }

    [Test]
    public async Task A_fresh_lane_falls_back_to_regular_items_when_no_fresh_items_remain()
    {
        var queue = new LaneQueue<int>([10, 20], preferFresh: [1]) { Allowed = 1 };
        var taken = new List<int>();

        await queue.ReadAsync(1, () => true, m =>
        {
            taken.Add(m);
            return Task.FromResult(true);
        }, preferFreshItem: () => true);

        await Assert.That(taken).IsEquivalentTo([1, 10, 20], CollectionOrdering.Matching);
        await Assert.That(queue.IsEmpty).IsTrue();
    }

    [Test]
    public async Task EnqueueFresh_hands_promoted_items_to_fresh_workers_first()
    {
        var q = new LaneQueue<int>([1, 2]);
        q.EnqueueFresh(99);
        var seen = new List<int>();
        var first = true;
        await q.ReadAsync(1, () => true, item =>
        {
            seen.Add(item);
            first = false;
            return Task.FromResult(true);
        }, () => first);

        await Assert.That(seen).IsEquivalentTo(new[] { 99, 1, 2 });
    }
}
