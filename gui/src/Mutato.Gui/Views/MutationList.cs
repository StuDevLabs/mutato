using System.Text.RegularExpressions;

using Mutato.Gui.Model;

using XenoAtom.Drawing;
using XenoAtom.Drawing.Text;
using XenoAtom.UI;
using XenoAtom.UI.Controls;
using XenoAtom.UI.Rendering;

namespace Mutato.Gui.Views;

/// <summary>The selected snippet's mutations, under its line: the original, then each mutant that replaces the same
/// span. Clicking one selects it.</summary>
internal sealed partial class MutationList(SourcePage page) : Component
{
    private const double Indent = 100;

    protected override Visual Build() =>
        // Only another span is another list; a click on a mutant in this one leaves it in place.
        new ComputedVisual(() => _span.Value is { } span && page.Run.Selected?.File == page.File
            ? CreateList(span)
            : new ZStack());

    private readonly Computed<SourceSpan?> _span = new(() => page.Run.Selected?.Span);

    private Visual CreateList(SourceSpan span)
    {
        var line = page.File.Line(span.StartLine);
        var (start, end) = page.File.SpanOnLine(span, span.StartLine) ?? (line.Length, line.Length);
        var indent = Math.Min(start, line.Length - line.AsSpan().TrimStart().Length);
        var before = line[indent..start];
        // What follows a span that ends on another line isn't on this one.
        var after = span.EndLine > span.StartLine ? "" : line[end..];

        var list = new VStack(
        [
            new ChangedCode(
                $"- {before}", line[start..end], after, static p => p.Removed, static p => p.RemovedBackground)
                .Margin(new InsetsF64(4 + SourceLine.MarkSize + 6, 1, 0, 1)),
            .. page.File.Mutants.Where(m => m.Span == span).Select(m => CreateMutant(m, before, after)),
        ])
        {
            Spacing = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        foreach (var child in list.Children)
        {
            child.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        return Ui.Ground(list, new GroundLook(static p => p.Panel) { Radius = 5 }, new InsetsF64(6))
            .Margin(new InsetsF64(Indent, 4, 12, 4)).HorizontalAlignment(HorizontalAlignment.Stretch);
    }

    private Button CreateMutant(Mutant mutant, string before, string after)
    {
        var replacement = mutant.Replacement ?? mutant.Symbol.Split("->") switch
        {
            [_, var to, ..] => to.Trim(),
            _ => "?",
        };
        var shown = replacement.Length == 0 ? "/* removed */" : LineBreak().Replace(replacement, " ");
        return Ui.Bare(
            new HStack(
                SourceView.MutantMark(page.Run, mutant),
                new ChangedCode($"+ {before}", shown, after, static p => p.Added, static p => p.AddedBackground)
                    .Grow(1),
                Ui.Line(
                    () =>
                    {
                        page.Run.Follow(mutant.File);
                        return $"{mutant.Op} · {(mutant.Running is null ? mutant.Status.Label : "running")}";
                    },
                    TextKind.Caption, static p => p.Dim))
            {
                Spacing = 6,
            },
            () => page.Run.Select(mutant))
            .Name($"Mutant {mutant.Id}: {mutant.Op} {shown}").IsChecked(() => page.Run.Selected == mutant);
    }

    [GeneratedRegex(@"\s*\n\s*")]
    private static partial Regex LineBreak();
}

/// <summary>A line of code with the part that changes on a ground of its own.</summary>
internal sealed class ChangedCode : Panel
{
    private readonly TextBlock _code;
    private readonly string _text;
    private readonly Range _changed;
    private readonly Func<Palette, ThemeColor> _ground;
    private (double Left, double Right) _place;

    public ChangedCode(
        string before, string changed, string after, Func<Palette, ThemeColor> ink, Func<Palette, ThemeColor> ground) : this(
            Ui.Line(before + changed + after, TextKind.Code, ink)) =>
        (_text, _changed, _ground) =
            (before + changed + after, before.Length..(before.Length + changed.Length), ground);

    private ChangedCode(TextBlock code) : base(code) =>
        (_code, _text, _ground) = (code, "", static p => p.Selected);

    protected override SizeHints OnMeasure(MeasureContext context)
    {
        _place = (
            Ui.WidthOfCode(context, _text, _changed.Start.Value), Ui.WidthOfCode(context, _text, _changed.End.Value));
        return new SizeHints(context.Measure(_code, LayoutConstraints.Unbounded).Natural) { ShrinkX = 1 };
    }

    protected override void OnArrange(ArrangeContext context) =>
        context.Arrange(_code, context.Bounds, HorizontalAlignment.Stretch, VerticalAlignment.Center);

    protected override void OnRender(DrawContext context)
    {
        using (context.Clipping(context.Bounds))
        {
            context.Fill(
                new RectF64(_place.Left, 0, _place.Right, context.Bounds.Bottom), 2, _ground(Palette.Of(context.Theme)));
            context.Draw(_code);
        }
    }
}
