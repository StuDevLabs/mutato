namespace Mutato.Gui.Model;

/// <summary>The part of the run a note came from.</summary>
public enum Stage
{
    Setup,
    Coverage,
    Sweep,
    Report,
}

/// <summary>
/// One of the run's notes, read back into parts. mutato writes each as a line of prose
/// (<c>  replay    : 371 kill(s) … (1.7s of lane time)</c>), which the terminal's cards parse the same way
/// (<c>CardNote</c> in <c>RunCards.cs</c>): a topic label, a <c>!</c> for a warning, and further-indented lines that
/// continue the note above.
/// </summary>
/// <param name="Head">What happened: the note's first clause.</param>
/// <param name="Rest">The rest of it: reasons, timings, what to pass instead.</param>
/// <param name="More">Its continuation lines.</param>
public sealed record Note(
    double Ms, Stage Stage, string Topic, string Head, string Rest, IReadOnlyList<string> More, bool Warn)
{
    /// <summary>Its place among the run's notes, which stays the same when a line joins it.</summary>
    public int Index
    {
        get; init;
    }

    /// <summary>Reads <paramref name="line"/>, which arrived during <paramref name="stage"/>.</summary>
    public static Note Parse(double ms, Stage stage, string line, bool warn)
    {
        var trimmed = line.Trim();
        var (topic, text) = Labelled(trimmed.TrimStart('!', ' ')) ?? Spaced(line) ?? Borrowed(
            trimmed.TrimStart('!', ' '));
        if (topic == "build" && text.StartsWith("build ", StringComparison.Ordinal))
        {
            // A build line's borrowed topic would read twice: "build  build up-to-date".
            text = text["build ".Length..];
        }
        var (head, rest) = Split(Plurals(text));
        // The sweep's plan (its budget, its cold runs, its lanes) is printed before the sweep starts.
        var planned = stage == Stage.Coverage && topic is "budget" or "cold" or "lanes" or "memory";
        return new Note(ms, planned ? Stage.Sweep : stage, topic.Length == 0 ? "note" : topic, head, rest, [],
            warn || trimmed.StartsWith('!'));
    }

    /// <summary>Whether <paramref name="line"/> continues the note above it: notes sit two spaces in, their
    /// continuations further.</summary>
    public static bool IsContinuation(string line) => line.StartsWith("    ", StringComparison.Ordinal);

    /// <summary><c>topic : text</c>, where the topic is one or two words.</summary>
    private static (string, string)? Labelled(string text)
    {
        if (text.IndexOf(':') is not (>= 0 and var colon))
        {
            return null;
        }
        var rest = text[(colon + 1)..];
        var body = rest.TrimStart();
        var topic = text[..colon].Trim().TrimStart('-');
        var words = topic.Split(' ');
        var isLabel = body.Length < rest.Length && body.Length > 0 && words.Length <= 2
            && words.All(
                static w => w.Length > 0 && w.All(static c => char.IsLetterOrDigit(c) || c is '-' or '.' or '_'));
        return isLabel ? (topic, body.TrimEnd()) : null;
    }

    /// <summary><c>  topic   text</c>: the history line's form.</summary>
    private static (string, string)? Spaced(string line)
    {
        if (!line.StartsWith("  ", StringComparison.Ordinal) || line.Length < 3 || !char.IsAsciiLetterLower(line[2]))
        {
            return null;
        }
        var text = line[2..];
        if (text.IndexOf("   ", StringComparison.Ordinal) is not (>= 0 and var gap))
        {
            return null;
        }
        var (topic, body) = (text[..gap], text[gap..].Trim());
        return topic.Contains(' ') || body.Length == 0 ? null : (topic, body);
    }

    /// <summary>With no label, the first plain word of the first two: "58 cold full-suite runs …" files under "cold".
    /// </summary>
    private static (string, string) Borrowed(string text)
    {
        if (text.StartsWith("second unmutated pass", StringComparison.Ordinal))
        {
            return ("recheck", text);
        }
        if (text.StartsWith("built ", StringComparison.Ordinal))
        {
            return ("build", text);
        }
        var word = text
            .Split(' ')
            .Take(2)
            .FirstOrDefault(static w => w.Length is >= 3 and <= 10 && w.All(char.IsLetter));
        return (word ?? "", text);
    }

    /// <summary>"1 kill(s)" as "1 kill" and "371 kill(s)" as "371 kills", by the last whole number before it.</summary>
    private static string Plurals(string text)
    {
        if (!text.Contains("(s)", StringComparison.Ordinal))
        {
            return text;
        }
        ulong? count = null;
        var words = text.Split(' ');
        for (var i = 0; i < words.Length; i++)
        {
            if (ulong.TryParse(words[i].Replace(",", ""), out var n))
            {
                count = n;
            }
            words[i] = words[i].Replace("(s)", count == 1 ? "" : "s");
        }
        return string.Join(' ', words);
    }

    /// <summary>A note's first clause, and the rest of it.</summary>
    private static (string Head, string Tail) Split(string text)
    {
        var (at, length) = (int.MaxValue, 0);
        foreach (var separator in (ReadOnlySpan<string>)[" — ", "; ", " (", " · "])
        {
            if (text.IndexOf(separator, StringComparison.Ordinal) is > 0 and var i && i < at)
            {
                (at, length) = (i, separator.Length);
            }
        }
        for (var i = text.IndexOf(". ", StringComparison.Ordinal); i >= 0 && i < at; i = text.IndexOf(
            ". ",
            i + 1,
            StringComparison.Ordinal))
        {
            if (i > 0 && i + 2 < text.Length && char.IsUpper(text[i + 2]))
            {
                (at, length) = (i, 2);
            }
        }
        if (length == 0)
        {
            return (text.TrimEnd('.'), "");
        }

        var rest = text[(at + length)..].Trim();
        if (text.AsSpan(at).StartsWith(" ("))
        {
            // A bracket opened right after the first clause reads without it when it closes the note.
            rest = rest.EndsWith(')') && !rest.AsSpan(0, rest.Length - 1).ContainsAny('(', ')')
                ? rest[..^1]
                : $"({rest}";
        }
        return (text[..at], rest);
    }
}
