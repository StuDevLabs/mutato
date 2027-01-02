using XenoAtom.Drawing;
using XenoAtom.Drawing.Text;
using XenoAtom.UI;
using XenoAtom.UI.Controls;
using XenoAtom.UI.Input;
using XenoAtom.UI.Rendering;

namespace Mutato.Gui.Views;

/// <summary>The small pieces every part of the window is made of.</summary>
internal static class Ui
{
    /// <summary>How much larger than usual the system asks text to be, for a column as wide as its text.</summary>
    public static double TextScale => Application.Current.Theme.Sizes.TextScale;

    /// <summary>Text on one line, cut with an ellipsis when there's no room for it.</summary>
    public static TextBlock Line(Func<string?> text, TextKind kind, Func<Palette, ThemeColor> color) =>
        new TextBlock { Kind = kind, Wrapping = TextWrapping.NoWrap }.Text(text).Color(() => color(Palette.Now));

    public static TextBlock Line(string text, TextKind kind, Func<Palette, ThemeColor> color) =>
        new TextBlock(text) { Kind = kind, Wrapping = TextWrapping.NoWrap }.Color(() => color(Palette.Now));

    /// <summary>Text that wraps.</summary>
    public static TextBlock Prose(Func<string?> text, Func<Palette, ThemeColor> color) =>
        new TextBlock { Kind = TextKind.BodySmall }.Text(text).Color(() => color(Palette.Now));

    public static Visual Space() => new ZStack { Grow = 1 };

    /// <summary>A surface in one of the palette's colours.</summary>
    public static Plate Ground(Visual content, GroundLook look, InsetsF64 padding = default) =>
        new Plate(content) { Padding = padding }.Use(look);

    /// <summary>A button that looks like its content, with a wash under the pointer.</summary>
    public static Button Bare(Visual content, Action press, BareLook? look = null) =>
        new Button(content) { Cursor = CursorShape.Hand }.Click(press).Use(look ?? BareLook.Row);

    /// <summary>How far the first <paramref name="length"/> characters of <paramref name="text"/> reach. A letter after
    /// them keeps a space at their end from being left out.</summary>
    public static double WidthOfCode(MeasureContext context, string text, int length)
    {
        const int many = 64;
        var advance = context.MeasureText(new string('x', many), TextKind.Code).Width / many;
        var before = text.AsSpan(0, length);
        // Code is set in one width, so only a line with something wider in it needs its text measured.
        return before.ContainsAnyExceptInRange(' ', '~')
            ? context.MeasureText($"{before}x", TextKind.Code).Width - advance
            : length * advance;
    }
}

/// <summary>A flat surface with a hairline around it or along some of its sides.</summary>
internal sealed class GroundLook(Func<Palette, ThemeColor> fill, Func<Palette, ThemeColor>? line = null) : TimbrePlate
{
    public double Radius
    {
        get; init;
    }

    /// <summary>The sides the hairline runs along, for a surface that isn't rounded: 1 for each that has one.</summary>
    public InsetsF64 Sides
    {
        get; init;
    } = new(1);

    protected override void DrawFace(Plate control, DrawContext context)
    {
        var palette = Palette.Of(context.Theme);
        var bounds = context.Bounds;
        context.Fill(bounds, Radius, fill(palette));
        var color = (line ?? (static p => p.Line))(palette);
        if (Radius > 0)
        {
            context.Outline(bounds, Radius, 1, color);
            return;
        }
        context.Fill(new RectF64(0, 0, Sides.Left, bounds.Bottom), color);
        context.Fill(new RectF64(0, 0, bounds.Right, Sides.Top), color);
        context.Fill(new RectF64(bounds.Right - Sides.Right, 0, bounds.Right, bounds.Bottom), color);
        context.Fill(new RectF64(0, bounds.Bottom - Sides.Bottom, bounds.Right, bounds.Bottom), color);
    }
}

/// <summary>Draws a button as its content alone, with a wash under the pointer or while <see cref="Button.IsChecked"/>.
/// </summary>
internal sealed class BareLook(InsetsF64 padding, HorizontalAlignment alignment) : TimbreButton
{
    /// <summary>A whole row of a list, edge to edge.</summary>
    public static BareLook Row
    {
        get;
    } = new(new InsetsF64(4, 1), HorizontalAlignment.Stretch);

    /// <summary>A group in the status bar.</summary>
    public static BareLook Group
    {
        get;
    } = new(new InsetsF64(8, 4), HorizontalAlignment.Start);

    public override SizeHints Measure(Button control, MeasureContext context) =>
        context.Content(control, padding, TextKind.BodySmall);

    public override void Arrange(Button control, ArrangeContext context)
    {
        if (control.Content is { } content)
        {
            context.Arrange(
                content, context.Bounds.Deflate(context.Round(padding)), alignment, VerticalAlignment.Center);
        }
    }

    protected override void DrawFace(Button control, DrawContext context)
    {
        if (control.IsHovered || control.IsChecked == true)
        {
            context.Fill(context.Bounds, GetRadius(context), Palette.Of(context.Theme).Selected);
        }
    }

    protected override void DrawMark(Button control, DrawContext context)
    {
    }

    protected override ThemeColor GetInk(Button control) => Palette.Of(Application.Current.Theme).Text;
}

/// <summary>A small square in a mutant's or a lane's colour, breathing while the thing it stands for runs.</summary>
internal sealed class Mark(double size, Func<Palette, ThemeColor> color, Func<bool>? isRunning = null) : Visual
{
    public static Pulse Breath
    {
        get;
    } = Pulse.Breathe(new Motion(TimeSpan.FromMilliseconds(800), 0), low: .5);

    protected override SizeHints OnMeasure(MeasureContext context) => new(context.RoundUp(new SizeF64(size, size)));

    protected override void OnRender(DrawContext context)
    {
        var fill = color(Palette.Of(context.Theme));
        if (isRunning?.Invoke() == true)
        {
            using (context.Pulsing(Breath))
            {
                context.Fill(context.Bounds, size / 5, fill);
            }
        }
        else
        {
            context.Fill(context.Bounds, size / 5, fill);
        }
    }
}
