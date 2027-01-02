using System.Text.Json;

namespace Mutato.Gui.Model;

/// <summary>What arrived since the last look: the lines, how many more couldn't be read, and whether the source has
/// ended.</summary>
public readonly record struct Delivery(IReadOnlyList<FeedLine> Lines, int BadLines, bool IsEnd);

/// <summary>
/// Lines read but not yet applied, shared between the thread reading the feed and the window's. The window takes
/// everything at once, so a burst of thousands of verdicts costs it one update.
/// </summary>
/// <param name="arrived">Called on the reading thread after each addition; it must be cheap and must not block.</param>
public sealed class Inbox(Action arrived)
{
    private readonly Lock _gate = new();
    private List<FeedLine> _lines = [];
    private int _badLines;
    private bool _isEnd;

    public void Add(FeedLine line)
    {
        lock (_gate)
        {
            _lines.Add(line);
        }
        arrived();
    }

    public void Close()
    {
        lock (_gate)
        {
            _isEnd = true;
        }
        arrived();
    }

    public Delivery TakeAll()
    {
        lock (_gate)
        {
            var delivery = new Delivery(_lines, _badLines, _isEnd);
            (_lines, _badLines) = ([], 0);
            return delivery;
        }
    }

    private void AddBadLine()
    {
        lock (_gate)
        {
            _badLines++;
        }
        arrived();
    }

    /// <summary>Adds each line of <paramref name="reader"/> and closes the inbox at its end, however it ends. With a
    /// <paramref name="pace"/>, a line waits for its time. At the first line past <paramref name="untilMs"/> it stops
    /// and leaves the inbox open, as it would be at that time in the run.</summary>
    public void Fill(TextReader reader, Pace? pace = null, double untilMs = double.PositiveInfinity)
    {
        try
        {
            while (reader.ReadLine() is { } text)
            {
                try
                {
                    if (Feed.Parse(text) is { } line)
                    {
                        if (line.Ms > untilMs)
                        {
                            return;
                        }
                        pace?.WaitFor(line.Ms);
                        Add(line);
                    }
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException)
                {
                    AddBadLine();
                }
            }
        }
        catch (IOException)
        {
            // The pipe broke: the run is over, and the model says the feed ended early.
        }
        Close();
    }

    /// <summary>As the other, for lines that are already read.</summary>
    public void Fill(IEnumerable<FeedLine> lines, Pace? pace = null, double untilMs = double.PositiveInfinity)
    {
        foreach (var line in lines)
        {
            if (line.Ms > untilMs)
            {
                return;
            }
            pace?.WaitFor(line.Ms);
            Add(line);
        }
        Close();
    }
}

/// <summary>Holds a replayed line back until its time in the run, divided by <paramref name="speed"/>.</summary>
/// <param name="wait">Blocks the reading thread for the time given.</param>
public sealed class Pace(double speed, TimeProvider clock, Action<TimeSpan> wait)
{
    private readonly long _start = clock.GetTimestamp();

    public void WaitFor(double ms)
    {
        var due = ms / speed;
        // A time no run reaches (negative, or past a day) is released at once rather than holding up the lines after it.
        if (!(due > 0 && due < TimeSpan.MillisecondsPerDay))
        {
            return;
        }
        var left = TimeSpan.FromMilliseconds(due) - clock.GetElapsedTime(_start);
        if (left > TimeSpan.Zero)
        {
            wait(left);
        }
    }
}
