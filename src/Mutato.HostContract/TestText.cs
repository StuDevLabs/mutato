using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Mutato.HostContract;

/// <summary>
/// A test's names and messages as text mutato can write and hash. A display name holds the test's arguments as the
/// framework formats them, and a string argument can be any UTF-16, a lone surrogate included: code that encodes text
/// tests one on purpose. No UTF-8 can carry a lone surrogate; a strict encoder throws on it and a lenient one turns
/// every lone surrogate into the same replacement character.
/// </summary>
public static class TestText
{
    /// <summary>
    /// <paramref name="text"/> with each lone surrogate spelled as its escape, <c>\uD800</c>: valid UTF-16 that any
    /// line, file or report can carry, and that reads as the argument the test was given. Text without one comes back
    /// as it is.
    /// </summary>
    public static string EscapeLoneSurrogates(string text)
    {
        var i = IndexOfLoneSurrogate(text, 0);
        if (i < 0)
        {
            return text;
        }

        var sb = new StringBuilder(text.Length + 8);
        var start = 0;
        for (; i >= 0; i = IndexOfLoneSurrogate(text, start))
        {
            sb.Append(text, start, i - start)
                .Append("\\u")
                .Append(((int)text[i]).ToString("X4", CultureInfo.InvariantCulture));
            start = i + 1;
        }
        return sb.Append(text, start, text.Length - start).ToString();
    }

    /// <summary>
    /// The bytes to hash <paramref name="text"/> by: its UTF-8, with each lone surrogate encoded as though it were a
    /// code point of its own (as WTF-8 does). Valid text gets exactly its UTF-8, so its hash is what it always was,
    /// and two names that differ only in their lone surrogates keep different bytes.
    /// </summary>
    public static byte[] HashBytes(string text)
    {
        var i = IndexOfLoneSurrogate(text, 0);
        if (i < 0)
        {
            return Encoding.UTF8.GetBytes(text);
        }

        var bytes = new byte[Encoding.UTF8.GetMaxByteCount(text.Length)];
        var n = 0;
        var start = 0;
        for (; i >= 0; i = IndexOfLoneSurrogate(text, start))
        {
            n += Encoding.UTF8.GetBytes(text.AsSpan(start, i - start), bytes.AsSpan(n));
            var c = text[i];
            bytes[n++] = (byte)(0xE0 | (c >> 12));
            bytes[n++] = (byte)(0x80 | ((c >> 6) & 0x3F));
            bytes[n++] = (byte)(0x80 | (c & 0x3F));
            start = i + 1;
        }
        n += Encoding.UTF8.GetBytes(text.AsSpan(start), bytes.AsSpan(n));
        return bytes[..n];
    }

    /// <summary>
    /// <paramref name="text"/> without terminal escape sequences: the colours a tool the test ran wrote for its own
    /// terminal, which a report shows as noise and a terminal acts on. Text without one comes back as it is.
    /// </summary>
    public static string StripTerminalEscapes(string text) =>
        text.Contains('\x1b') ? TerminalEscape.Replace(text, "") : text;

    // A CSI sequence (colours, cursor moves), an OSC one (titles, links) up to its terminator, or a charset switch
    // (ESC ( B); of anything else, the ESC alone, as what follows it can be the message's own text.
    private static readonly Regex TerminalEscape = new(
        @"\x1b(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1b]*(?:\x07|\x1b\\)|[ -/]+[0-~])?", RegexOptions.CultureInvariant);

    private static int IndexOfLoneSurrogate(string text, int from)
    {
        for (var i = from; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i]))
            {
                continue;
            }

            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
                continue;
            }

            return i;
        }
        return -1;
    }
}
