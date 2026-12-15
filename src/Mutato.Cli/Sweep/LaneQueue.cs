using System.Collections.Concurrent;

namespace Mutato.Cli.Sweep;

/// <summary>
/// What a warm sweep has left to read, and the rule its lanes take it by: a lane takes the next item while its number
/// is within <see cref="Allowed"/>, so the lanes above a count lowered for memory stop after their current item.
/// An item read and put back (<see cref="Enqueue"/>) goes to whichever lane takes next.
/// </summary>
internal sealed class LaneQueue<T>(IEnumerable<T> items)
{
    private readonly ConcurrentQueue<T> queue = new(items);
    private volatile int allowed = int.MaxValue;

    /// <summary>The highest lane number that may take another item.</summary>
    public int Allowed
    {
        get => allowed;
        set => allowed = value;
    }

    public bool IsEmpty => queue.IsEmpty;

    public void Enqueue(T item) => queue.Enqueue(item);

    /// <summary>What no lane has taken yet.</summary>
    public IReadOnlyCollection<T> Untaken => queue.ToArray();

    /// <summary>Lane <paramref name="lane"/>'s loop: takes and reads one item at a time while <paramref name="go"/>
    /// holds and the lane is allowed, until the queue is empty.</summary>
    /// <param name="read">Reads an item; false ends the lane at once.</param>
    /// <returns>False when <paramref name="read"/> ended the lane.</returns>
    public async Task<bool> ReadAsync(int lane, Func<bool> go, Func<T, Task<bool>> read)
    {
        while (go() && lane <= allowed && queue.TryDequeue(out var item))
        {
            if (!await read(item))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Waits until every lane in <paramref name="lanes"/> has ended, then reads on one more lane what they
    /// left, while <paramref name="mayRead"/> holds. A lane above <see cref="Allowed"/> can put an item back after the
    /// lanes allowed found the queue empty and ended, and it may not take that item itself.</summary>
    /// <param name="lane">Starts lane number n and reads until it ends; lane 1 is always allowed.</param>
    public async Task RunAsync(IEnumerable<Task> lanes, Func<int, Task> lane, Func<bool> mayRead)
    {
        await Task.WhenAll(lanes);
        if (!queue.IsEmpty && mayRead())
        {
            await lane(1);
        }
    }
}
