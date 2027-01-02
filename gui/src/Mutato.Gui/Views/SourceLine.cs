using Mutato.Gui.Model;

using XenoAtom.Drawing;
using XenoAtom.Drawing.Text;
using XenoAtom.UI;
using XenoAtom.UI.Accessibility;
using XenoAtom.UI.Controls;
using XenoAtom.UI.Input;
using XenoAtom.UI.Rendering;

namespace Mutato.Gui.Views;

/// <summary>One line of a file: its number, a square per mutant that starts on it, and its code with every mutated
/// stretch underlined and clickable.</summary>
internal sealed partial class SourceLine : Panel
{
    public const double MarkSize = 9;
    public const double MarkPitch = 11;
    private const double NumberWidth = 44;

    private readonly SourcePage _page;
    private readonly State<int> _line;
    private readonly TextBlock _code;

    // Where each snippet starts and ends, from the start of the code. Set as the line is measured.
    private (double Start, double End)[] _places = [];

    public SourceLine(SourcePage page, State<int> line) : this(
            page,
            line,
            new TextBlock { Kind = TextKind.Code, Wrapping = TextWrapping.NoWrap })
    {
    }

    private SourceLine(SourcePage page, State<int> line, TextBlock code) : base(code)
    {
        (_page, _line, _code) = (page, line, code);
        code.Text(() => page.File.Line(line.Value)).Spans(() => page.ColorsOf(line.Value))
            .Color(static () => Palette.Now.CodeText);
    }

    /// <summary>The snippet under the pointer, or -1.</summary>
    [Bindable]
    public partial int Hovered
    {
        get; private set;
    } = -1;

    public int Line => _line.Value;

    private double CodeLeft => NumberWidth + _page.GutterWidth;

    protected override bool IsPointerTarget => true;

    protected override SizeHints OnMeasure(MeasureContext context)
    {
        var text = _page.File.Line(_line.Value);
        var snippets = _page.SnippetsOn(_line.Value);
        _places = new (double, double)[snippets.Count];
        for (var i = 0; i < _places.Length; i++)
        {
            _places[i] = (Ui.WidthOfCode(context, text, snippets[i].Start), Ui.WidthOfCode(
                context,
                text,
                snippets[i].End));
        }
        var size = context.Measure(_code, LayoutConstraints.Unbounded).Natural;
        _page.LineHeight = size.Height;
        return new SizeHints(context.RoundUp(new SizeF64(CodeLeft + size.Width, size.Height)))
        {
            GrowX = 1,
            ShrinkX = 1
        };
    }

    protected override void OnArrange(ArrangeContext context) =>
        context.Arrange(
            _code, new RectF64(CodeLeft, 0, Math.Max(CodeLeft, context.Bounds.Right), context.Bounds.Bottom),
            HorizontalAlignment.Stretch, VerticalAlignment.Center);

    protected override void OnRender(DrawContext context)
    {
        _page.Run.Follow(_page.File);
        var palette = Palette.Of(context.Theme);
        var selected = _page.Run.Selected;
        DrawNumber(context, palette);
        DrawMarks(context, palette, selected);

        var bounds = context.Bounds;
        using (context.Clipping(new RectF64(CodeLeft, 0, Math.Max(CodeLeft, bounds.Right), bounds.Bottom)))
        {
            var snippets = _page.SnippetsOn(_line.Value);
            for (var i = 0; i < snippets.Count; i++)
            {
                if (Covers(snippets[i], selected))
                {
                    context.Fill(PlaceOf(i, 0, bounds.Height), palette.Selected);
                }
                if (IsHovered && Hovered == i)
                {
                    context.Fill(PlaceOf(i, 0, bounds.Height), 3, palette.Hovered);
                }
            }
            context.Draw(_code);
            for (var i = 0; i < snippets.Count; i++)
            {
                var shown = Covers(snippets[i], selected) ? selected! : snippets[i].Shown;
                context.Fill(PlaceOf(i, bounds.Height - 2.5, bounds.Height - 1), palette.Of(shown));
            }
        }
    }

    public RectF64 PlaceOf(int snippet, double top, double bottom) =>
        new(CodeLeft + _places[snippet].Start, top, CodeLeft + _places[snippet].End, bottom);

    private static bool Covers(Snippet snippet, Mutant? mutant)
    {
        if (mutant is null)
        {
            return false;
        }
        for (var i = 0; i < snippet.Mutants.Count; i++)
        {
            if (snippet.Mutants[i] == mutant)
            {
                return true;
            }
        }
        return false;
    }

    private void DrawNumber(DrawContext context, Palette palette)
    {
        Span<char> number = stackalloc char[12];
        _line.Value.TryFormat(number, out var length);
        var width = context.MeasureText(number[..length], TextKind.Code).Width;
        context.Text(
            number[..length], RectF64.FromSize(NumberWidth - 8 - width, 0, width, context.Bounds.Height), TextKind.Code,
            palette.Faint);
    }

    private void DrawMarks(DrawContext context, Palette palette, Mutant? selected)
    {
        var mutants = _page.File.MutantsOn(_line.Value);
        for (var i = 0; i < mutants.Count; i++)
        {
            var mark = RectF64.FromSize(
                NumberWidth + 1 + (i * MarkPitch), (context.Bounds.Height - MarkSize) / 2, MarkSize, MarkSize);
            if (mutants[i] == selected)
            {
                context.Fill(mark.Inflate(1.5), 3, palette.Text);
            }
            if (mutants[i].Running is not null)
            {
                using (context.Pulsing(Mark.Breath))
                {
                    context.Fill(mark, 1.5, palette.Of(mutants[i]));
                }
            }
            else
            {
                context.Fill(mark, 1.5, palette.Of(mutants[i]));
            }
        }
    }

    private int SnippetAt(PointF64 at)
    {
        for (var i = 0; i < _places.Length; i++)
        {
            if (at.X >= CodeLeft + _places[i].Start && at.X < CodeLeft + _places[i].End)
            {
                return i;
            }
        }
        return -1;
    }

    private Mutant? MarkAt(PointF64 at)
    {
        var mutants = _page.File.MutantsOn(_line.Value);
        var index = (int)Math.Floor((at.X - NumberWidth) / MarkPitch);
        return index >= 0 && index < mutants.Count ? mutants[index] : null;
    }

    protected override void OnPointerMoved(ref PointerEvent e)
    {
        var at = e.GetPosition(this);
        Hovered = SnippetAt(at);
        Cursor = Hovered >= 0 || MarkAt(at) is not null ? CursorShape.Hand : null;
    }

    protected override void OnPointerPressed(ref PointerEvent e)
    {
        // The second of two quick clicks steps on like any other. The list would take the pair for a double click on its
        // row and select the line's first mutant.
        var at = e.GetPosition(this);
        e.IsHandled |= e.ClickCount > 1 && (SnippetAt(at) >= 0 || MarkAt(at) is not null);
    }

    protected override void OnPointerClicked(ref PointerEvent e)
    {
        var at = e.GetPosition(this);
        if (MarkAt(at) is { } mutant)
        {
            _page.Run.Select(mutant);
            e.IsHandled = true;
        }
        else if (SnippetAt(at) is >= 0 and var snippet)
        {
            _page.Step(_page.SnippetsOn(_line.Value)[snippet], _line.Value);
            e.IsHandled = true;
        }
    }

    protected override void Describe(ref Semantics semantics)
    {
        _page.Run.Follow(_page.File);
        semantics.Role = Role.Code;
        semantics.Name = $"Line {_line.Value}";
        var mutants = _page.File.MutantsOn(_line.Value);
        semantics.Value = mutants.Count == 0
            ? null
            : string.Join(", ", mutants.Select(static m => $"{m.Op} {m.Status.Label}"));
    }
}

/// <summary>The list of a file's lines: no space around its rows but a little above the first and below the last.
/// </summary>
internal sealed class CodeListLook : TimbreListView
{
    protected override InsetsF64 Padding => new(0, 6);
}

/// <summary>A row as high as its line of code and as wide as the list, so the underlines of two lines never part.
/// </summary>
internal sealed class CodeRowLook : TimbreListRow
{
    public override SizeHints Measure(ListRow control, MeasureContext context) =>
        context.Content(control, default, TextKind.Code);

    public override void Arrange(ListRow control, ArrangeContext context)
    {
        if (control.Content is { } content)
        {
            context.Arrange(content, context.Bounds, HorizontalAlignment.Stretch, VerticalAlignment.Stretch);
        }
    }

    protected override void DrawFace(ListRow control, DrawContext context)
    {
    }
}
