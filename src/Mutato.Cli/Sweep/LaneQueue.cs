using System.Collections.Concurrent;

namespace Mutato.Cli.Sweep;

/// <summary>
/// What a warm sweep has left to read, and the rule its lanes take it by: a lane takes the next item while its number
/// is within <see cref="Allowed"/>, so the lanes above a count lowered for memory stop after their current item.
/// Items in <paramref name="preferFresh"/> are handed first to a lane whose worker has run nothing yet (avoiding a
/// later fresh-worker respawn) and drained by any lane once the main queue is empty. An item read and put back
/// (<see cref="Enqueue"/>) goes to whichever lane takes next.
/// </summary>
internal sealed class LaneQueue<T>(IEnumerable<T> items, IEnumerable<T>? preferFresh = null)
{
    private readonly ConcurrentQueue<T> queue = new(items);
    private readonly ConcurrentQueue<T> fresh = new(preferFresh ?? []);
    private volatile int allowed = int.MaxValue;

    /// <summary>The highest lane number that may take another item.</summary>
    public int Allowed
    {
        get => allowed;
        set => allowed = value;
    }

    public bool IsEmpty => queue.IsEmpty && fresh.IsEmpty;

    public void Enqueue(T item) => queue.Enqueue(item);

    /// <summary>Adds an item to the fresh-preferring queue so the next untouched worker picks it up first.</summary>
    public void EnqueueFresh(T item) => fresh.Enqueue(item);

    /// <summary>What no lane has taken yet.</summary>
    public IReadOnlyCollection<T> Untaken => [.. fresh, .. queue];

    /// <summary>Lane <paramref name="lane"/>'s loop: takes and reads one item at a time while <paramref name="go"/>
    /// holds and the lane is allowed, until the queue is empty.</summary>
    /// <param name="read">Reads an item; false ends the lane at once.</param>
    /// <param name="preferFreshItem">When true, takes from the fresh-preferring queue first so an already-fresh worker
    /// satisfies a mutant that would otherwise respawn one.</param>
    /// <returns>False when <paramref name="read"/> ended the lane.</returns>
    public async Task<bool> ReadAsync(int lane, Func<bool> go, Func<T, Task<bool>> read,
        Func<bool>? preferFreshItem = null)
    {
        while (go() && lane <= allowed && TryDequeue(preferFreshItem?.Invoke() == true, out var item))
        {
            if (!await read(item!))
            {
                return false;
            }
        }

        return true;
    }

    private bool TryDequeue(bool preferFreshFirst, out T? item) => preferFreshFirst
        ? fresh.TryDequeue(out item) || queue.TryDequeue(out item)
        : queue.TryDequeue(out item) || fresh.TryDequeue(out item);

    /// <summary>Waits until every lane in <paramref name="lanes"/> has ended, then reads on one more lane what they
    /// left, while <paramref name="mayRead"/> holds. A lane above <see cref="Allowed"/> can put an item back after the
    /// lanes allowed found the queue empty and ended, and it may not take that item itself.</summary>
    /// <param name="lane">Starts lane number n and reads until it ends; lane 1 is always allowed.</param>
    public async Task RunAsync(IEnumerable<Task> lanes, Func<int, Task> lane, Func<bool> mayRead)
    {
        await Task.WhenAll(lanes);
        if (!IsEmpty && mayRead())
        {
            await lane(1);
        }
    }
}
