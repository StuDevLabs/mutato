using System.Text;

using Mutato.Gui.Model;

namespace Mutato.Gui;

/// <summary>Where feed lines come from: mutato on stdin, a recorded file replayed at some speed, or a made-up run.
/// </summary>
internal static class FeedSource
{
    /// <summary>Starts filling <paramref name="inbox"/>, on a thread of its own unless it all comes at once.</summary>
    public static void Start(Options options, Inbox inbox, TimeProvider clock)
    {
        if (options.IsInstant)
        {
            Fill(options, inbox, pace: null);
            return;
        }
        var pace = options.IsLive ? null : new Pace(options.Speed, clock, Thread.Sleep);
        new Thread(() => Fill(options, inbox, pace)) { IsBackground = true, Name = "feed-reader" }.Start();
    }

    private static void Fill(Options options, Inbox inbox, Pace? pace)
    {
        var untilMs = options.UntilMs ?? double.PositiveInfinity;
        if (options.Demo is { } count)
        {
            inbox.Fill(DemoRun.Lines(count), pace, untilMs);
            return;
        }
        try
        {
            using var reader = new StreamReader(
                options.Replay is { } path ? File.OpenRead(path) : Console.OpenStandardInput(), Encoding.UTF8);
            inbox.Fill(reader, pace, untilMs);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            inbox.Add(new FeedLine(0, new NoteEvent($"can't read {options.Replay}: {e.Message}", Warn: true)));
            inbox.Close();
        }
    }
}
