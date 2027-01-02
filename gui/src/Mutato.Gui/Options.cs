using System.Globalization;

namespace Mutato.Gui;

/// <summary>What the window was started to show.</summary>
internal sealed record Options
{
    public const string Help =
        """
        mutato-gui [--replay FILE | --demo N] [--speed X] [--until SECONDS] [--show PATH-PART]
          with neither, reads the feed on stdin
          --speed 0 loads a replay or a demo at once, and so does --until, up to that time in the run
        """;

    public string? Replay
    {
        get; private init;
    }

    public int? Demo
    {
        get; private init;
    }

    public double Speed
    {
        get; private init;
    } = 1;

    public double? UntilMs
    {
        get; private init;
    }

    public string? Show
    {
        get; private init;
    }

    public bool WantsHelp
    {
        get; private init;
    }

    /// <summary>Whether mutato is at the other end: the feed is on stdin, and stdout hears an abort.</summary>
    public bool IsLive => Replay is null && Demo is null;

    /// <summary>Whether the whole feed is read before the window opens.</summary>
    public bool IsInstant => !IsLive && (Speed == 0 || UntilMs is not null);

    /// <param name="ignored">Takes each argument this reader doesn't know: a newer mutato may pass more.</param>
    public static Options Parse(ReadOnlySpan<string> args, Action<string> ignored)
    {
        var options = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : "";
            double? number = double.TryParse(value, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
            switch (args[i])
            {
                case "--replay":
                    options = options with { Replay = value };
                    break;
                case "--demo":
                    options = options with { Demo = (int)Math.Clamp(number ?? 600, 1, 1_000_000) };
                    break;
                case "--speed":
                    options = options with { Speed = Math.Max(0, number ?? 1) };
                    break;
                case "--until":
                    options = options with { UntilMs = number * 1000 };
                    break;
                case "--show":
                    options = options with { Show = value };
                    break;
                case "--title":
                    break;
                case "--help" or "-h":
                    return options with { WantsHelp = true };
                default:
                    ignored(args[i]);
                    continue;
            }
            i++;
        }
        return options;
    }
}
