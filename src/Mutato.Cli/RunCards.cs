using System.Text;
using System.Text.RegularExpressions;
using XenoAtom.Ansi;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Geometry;
using XenoAtom.Terminal.UI.Styling;
using Group = XenoAtom.Terminal.UI.Controls.Group;

namespace Mutato.Cli;

/// <summary>
/// The parts the interactive run is drawn from (E56, variant "panels"): rounded cards whose title and clock
/// sit in the border, a two-column label/value row, a note row with a hanging indent, thin progress lines,
/// right-scaled bars and a block-font score. Live mode only; plain output never touches this.
/// <para>
/// One palette for the whole run. Outcome colours are semantic (killed green, survived red, timeout gold,
/// no-cover grey). Phase colours are the summary's cool blue, teal and violet, so the two charts can't be
/// confused. Chrome (borders, rules, labels) is a blue-grey quiet enough to recede on a dark terminal and
/// still legible on a light one.
/// </para>
/// </summary>
internal static class RunCards
{
    public const string Accent = "#7aa2f7";
    public const string Live = "#7dcfff";
    public const string Kill = "#9ece6a";
    public const string Surv = "#f7768e";
    public const string Gold = "#e0af68";
    public const string NoCov = "#8a90b0";
    public const string Chrome = "#5a6285";
    public const string Label = "#8a93ba";
    public const string Faint = "#6c7499";
    public const string Build = "#6ca0f0";
    public const string Cover = "#37c0c0";
    public const string Warm = "#b58cff";
    public const string Cold = "#8a8a8a";

    /// <summary>The widest a card gets. Wider than this and the label column drifts too far from the value
    /// it names; a narrower terminal gets a card as wide as itself.</summary>
    private const int MaxWidth = 104;

    /// <summary>The label column: "cold probe" and a space. A longer topic is cut to fit (<see cref="LabelText"/>).</summary>
    public const int LabelWidth = 11;

    /// <summary>A label padded to the label column, cut short with "…" when it would touch its value.</summary>
    public static string LabelText(string label) =>
        Esc(Pad(label.Length < LabelWidth ? label : label[..(LabelWidth - 2)] + "…", LabelWidth));

    public const string Spinner = "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏";

    public static char SpinnerAt(long ms) => Spinner[(int)(ms / 80 % Spinner.Length)];

    /// <summary>The card width for this terminal, read when a card is built.</summary>
    public static int Width()
    {
        try
        {
            return Math.Clamp(Console.WindowWidth, 48, MaxWidth);
        }
        catch
        {
            return MaxWidth;
        }
    }

    public static Color ColorOf(string hex) =>
        Color.Rgb(Convert.ToByte(hex[1..3], 16), Convert.ToByte(hex[3..5], 16), Convert.ToByte(hex[5..7], 16));

    /// <summary>A rounded card, title top-left, an optional clock top-right and a status line in the
    /// bottom border. Width is fixed when it is built, so a live card doesn't change size as it fills.</summary>
    public static Group Card(
        Visual content,
        string titleMarkup,
        Visual? topRight = null,
        Visual? bottomLeft = null,
        string border = Chrome,
        int? width = null)
    {
        var g = new Group
        {
            Content = content,
            TopLeftText = Mk($" {titleMarkup} "),
            Padding = new Thickness(1, 0, 1, 0),
        };
        if (topRight is not null)
        {
            g.TopRightText = topRight;
        }

        if (bottomLeft is not null)
        {
            g.BottomLeftText = bottomLeft;
        }

        g.SetStyle(GroupStyle.Rounded with { BorderCellStyle = Style.None.WithForeground(ColorOf(border)) });
        var w = width ?? Width();
        g.MinWidth(w).MaxWidth(w).HorizontalAlignment(Align.Start);
        return g;
    }

    public static string Title(string text, string color = Accent) => $"[bold {color}]{Esc(text)}[/]";

    /// <summary>Markup from a finished string. <c>new Markup($"…")</c> binds XenoAtom's interpolation
    /// handler, which escapes every hole, so markup a helper built renders as literal brackets.</summary>
    public static Markup Mk(string markup) => new(markup);

    public static string Esc(string s) => AnsiMarkup.Escape(s);

    public static string Fg(string color, string text) => text.Length == 0 ? "" : $"[{color}]{text}[/]";

    public static string Dim(string text) => Fg(Faint, text);

    public static string Pad(string plain, int width) =>
        plain.Length >= width ? plain : plain + new string(' ', width - plain.Length);

    /// <summary>Shortened from the left, so a location keeps its file name and line:col.</summary>
    public static string TrimLeft(string plain, int width) =>
        plain.Length <= width ? plain : "…" + plain[^(width - 1)..];

    /// <summary>"label     value": the label dimmed and padded to the label column.</summary>
    public static string Row(string label, string valueMarkup) => $"[{Label}]{LabelText(label)}[/]{valueMarkup}";

    /// <summary>A status glyph, then a row.</summary>
    public static string Step(string glyphMarkup, string label, string valueMarkup) =>
        $"{glyphMarkup} {Row(label, valueMarkup)}";

    public static string Done => Fg(Kill, "✓");
    public static string Failed => Fg(Surv, "✗");
    public static string Pending => Dim("○");

    public static string Seconds(double s) => s < 60 ? $"{s:F1}s" : $"{(int)s / 60}m{(int)s % 60:00}s";

    /// <summary>A thin progress line: heavy filled run, light track.</summary>
    public static string Line(double fraction, int width, string fill = Accent)
    {
        fraction = double.IsNaN(fraction) ? 0 : Math.Clamp(fraction, 0, 1);
        var full = (int)Math.Round(fraction * width);
        return Fg(fill, new string('━', full)) + Fg(Chrome, new string('━', width - full));
    }

    /// <summary>A bar scaled to the group's max with ⅛-cell precision, padded to its width so a column
    /// after it stays aligned.</summary>
    public static string Bar(double v, double max, int width, string color)
    {
        var eighths = v <= 0 || max <= 0 ? 0 : Math.Max(1, (int)Math.Round(width * 8 * v / max));
        var bar = new string('█', eighths / 8) + (eighths % 8 > 0 ? "▏▎▍▌▋▊▉"[eighths % 8 - 1].ToString() : "");
        return Fg(color, bar) + new string(' ', Math.Max(0, width - bar.Length));
    }

    /// <summary>A note as it reads in a card: a status glyph, its topic in the label column and the prose
    /// beside it, wrapping under itself rather than under the label.</summary>
    public static Visual NoteRow(CardNote note, int cardWidth)
    {
        var glyph = note.Warn ? Fg(Gold, "!") : Dim("·");
        var head = Mk($"{glyph} [{Label}]{LabelText(note.Topic)}[/]").MinWidth(LabelWidth + 2).MaxWidth(LabelWidth + 2);
        var lines = new VStack().MaxWidth(BodyWidth(cardWidth));
        lines.Children.Add(new Markup(note.Warn ? Esc(note.Text) : Dim(Esc(note.Text))) { Wrap = true });
        foreach (var more in note.More)
        {
            lines.Children.Add(new Markup(Dim(Esc(more))) { Wrap = true });
        }

        return new HStack(head, lines);
    }

    /// <summary>A glyph and a label, then a value that wraps under itself rather than under the label.</summary>
    public static Visual LabelledRow(string glyph, string label, string value, int cardWidth) =>
        new HStack(
            Mk($"{glyph} [{Label}]{LabelText(label)}[/]").MinWidth(LabelWidth + 2).MaxWidth(LabelWidth + 2),
            new Markup(value) { Wrap = true }.MaxWidth(BodyWidth(cardWidth)));

    /// <summary><see cref="LabelledRow(string, string, string)"/> whose glyph and value change as it runs.</summary>
    public static Visual LabelledRow(State<string?> glyph, string label, State<string?> value, int cardWidth) =>
        new HStack(
            new Markup(() => $"{glyph.Value} [{Label}]{LabelText(label)}[/]")
                .MinWidth(LabelWidth + 2)
                .MaxWidth(LabelWidth + 2),
            new Markup(value) { Wrap = true }.MaxWidth(BodyWidth(cardWidth)));

    /// <summary>The width a row's value gets inside a card: the card less its borders, padding and the
    /// glyph-and-label column. Given explicitly because an HStack measures a wrapping child against the
    /// whole row and then lays it out narrower, which drops the wrapped text's last line.</summary>
    private static int BodyWidth(int cardWidth) => Math.Max(10, cardWidth - 4 - (LabelWidth + 2));

    /// <summary>A 3-row block font for the score: digits, '.' and '%'.</summary>
    public static string[] BigDigits(string text, string color)
    {
        var rows = new StringBuilder[3] { new(), new(), new() };
        foreach (var c in text)
        {
            // A character the font lacks (a culture's ',') takes the nearest glyph or a blank, never nothing.
            var g = Glyphs.TryGetValue(c, out var known) ? known : c == ',' ? Glyphs['.'] : [" ", " ", " "];

            for (int r = 0; r < 3; r++)
            {
                if (rows[r].Length > 0)
                {
                    rows[r].Append(' ');
                }

                rows[r].Append(g[r]);
            }
        }

        return rows.Select(r => $"[bold {color}]{r}[/]").ToArray();
    }

    private static readonly Dictionary<char, string[]> Glyphs = new()
    {
        ['0'] = ["█▀█", "█ █", "▀▀▀"],
        ['1'] = ["▀█ ", " █ ", "▀▀▀"],
        ['2'] = ["▀▀█", "█▀▀", "▀▀▀"],
        ['3'] = ["▀▀█", " ▀█", "▀▀▀"],
        ['4'] = ["█ █", "▀▀█", "  ▀"],
        ['5'] = ["█▀▀", "▀▀█", "▀▀▀"],
        ['6'] = ["█▀▀", "█▀█", "▀▀▀"],
        ['7'] = ["▀▀█", "  █", "  ▀"],
        ['8'] = ["█▀█", "█▀█", "▀▀▀"],
        ['9'] = ["█▀█", "▀▀█", "▀▀▀"],
        ['.'] = [" ", " ", "▀"],
        ['%'] = ["▀  ▄", " ▄▀ ", "▀  ▄"],
    };
}

/// <summary>
/// A note the engine prints as one line of prose, read back into its parts for a card. The engine's notes
/// already carry their topic as a <c>"  label    : text"</c> prefix (or <c>"  label   text"</c> for the
/// history line), a leading <c>!</c> for a warning, and continuation lines indented past the label.
/// Parsing that shape, rather than giving 40 call sites a second, structured form, keeps the plain output
/// they print byte-identical: plain mode never sees this type.
/// </summary>
internal sealed record CardNote(string Topic, string Text, bool Warn, bool Labelled = false)
{
    public List<string> More
    {
        get;
    } = [];

    private const int LabelWidthOf = RunCards.LabelWidth;

    private static readonly Regex LabelledLine = new(
        @"^\s{0,3}(?<warn>!\s*)?(?<topic>-{0,2}[A-Za-z][\w\-\.]*(?: [\w\-\.]+)?)\s*:\s+(?<text>\S.*)$",
        RegexOptions.CultureInvariant);

    private static readonly Regex Spaced = new(
        @"^\s{2}(?<topic>[a-z][\w\-]*)\s{3,}(?<text>\S.*)$",
        RegexOptions.CultureInvariant);

    /// <summary>True for a line that continues the note above it: notes sit two spaces in, and their
    /// continuation lines (FirstTouchScan's explanation, a list of flipped mutants) further.</summary>
    public static bool IsContinuation(string line) => line.StartsWith("    ", StringComparison.Ordinal);

    public static CardNote Parse(string line)
    {
        if (LabelledLine.Match(line) is { Success: true } m)
        {
            return new(
                m.Groups["topic"].Value.TrimStart('-'),
                m.Groups["text"].Value.Trim(),
                m.Groups["warn"].Success,
                true);
        }

        if (Spaced.Match(line) is { Success: true } s)
        {
            return new(s.Groups["topic"].Value, s.Groups["text"].Value.Trim(), false, true);
        }

        var text = line.Trim();
        var warn = text.StartsWith('!');
        text = warn ? text.TrimStart('!', ' ') : text;
        // No label: borrow the first plain word (3+ letters) of the first two, so "58 cold full-suite runs …" files
        // under "cold" and "a warm worker has asked …" under "warm".
        var topic = text
            .Split(' ', 3)
            .Take(2)
            .FirstOrDefault(w => w.Length is >= 3 and <= LabelWidthOf && w.All(char.IsLetter)) ?? "";
        return new(topic, text, warn);
    }
}
