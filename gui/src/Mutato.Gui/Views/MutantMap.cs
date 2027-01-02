using Mutato.Gui.Model;

using XenoAtom.Drawing;
using XenoAtom.UI;
using XenoAtom.UI.Accessibility;
using XenoAtom.UI.Controls;
using XenoAtom.UI.Input;
using XenoAtom.UI.Rendering;

namespace Mutato.Gui.Views;

/// <summary>One tile per source file, grouped by folder, with a small square per mutant in source order.</summary>
internal static class MutantMap
{
    public static Visual Create(RunView run) =>
        new EdgeLayout()
            .Top(new HStack(
                Ui.Line("Mutant map", TextKind.LabelStrong, static p => p.Text).Shrink(0),
                Ui.Line(
                    () => run.Model is { IsCatalogKnown: true } model
                        ? $"{Show.Plural(model.Mutants.Count, "mutant")} in {Show.Plural(model.Files.Count, "file")}"
                        : "—",
                    TextKind.BodySmall, static p => p.Dim).Shrink(0),
                Ui.Space(),
                Ui.Line("click a file or a square to open it", TextKind.BodySmall, static p => p.Faint))
            {
                Spacing = 8,
                Padding = new InsetsF64(14, 4, 14, 8),
            })
            .Center(new ScrollViewer(new ComputedVisual(
                () => run.HasFiles ? CreateSections(run, run.Files) : CreatePlaceholder(run)))
            { Name = "Mutant map" });

    private static Visual CreatePlaceholder(RunView run) =>
        Ui.Ground(
            Ui.Line(
                () => run.Model switch
                {
                    { IsCatalogKnown: true } => "The run found nothing to mutate.",
                    { IsFinished: true } => "The run ended before it had a mutant catalog.",
                    _ => "The map fills in once the build has produced the mutant catalog.",
                },
                TextKind.BodySmall, static p => p.Dim).HorizontalAlignment(HorizontalAlignment.Center),
            new GroundLook(static p => p.Background) { Radius = 6 }, new InsetsF64(40))
            .Margin(new InsetsF64(14, 0, 14, 14)).HorizontalAlignment(HorizontalAlignment.Stretch);

    private static WrapStack CreateSections(RunView run, IReadOnlyList<SourceFile> files)
    {
        // The root's own files first and the unmapped last, as the folders' names don't sort.
        var folders = files.GroupBy(static f => (f.IsUnmapped, f.Dir))
            .OrderBy(static g => g.Key.IsUnmapped).ThenBy(static g => g.Key.Dir, StringComparer.Ordinal);
        return new WrapStack(
        [
            .. folders.Select(folder => (Visual)new VStack(
                Ui.Line(
                    folder.Key switch
                    {
                        (true, _) => "no source mapping",
                        (_, "") => "./",
                        var (_, dir) => dir,
                    },
                    TextKind.Caption, static p => p.Faint),
                new WrapStack([.. folder.Select(file => (Visual)new FileTile(run, file))])
                {
                    Spacing = 6,
                    LineSpacing = 6,
                    // One stop for Tab; the arrows go from tile to tile.
                    FocusScope = FocusScope.Group,
                })
            {
                Spacing = 4,
            }),
        ])
        {
            Spacing = 14,
            LineSpacing = 14,
            Padding = new InsetsF64(14, 0, 14, 14),
        };
    }
}

/// <summary>
/// A file on the map. A square takes its lane's colour while a worker runs its mutant and settles to the verdict's
/// colour after. A run can have tens of thousands of mutants, so a square is never a visual of its own: the tile draws
/// them all, again only when one of them changed.
/// </summary>
internal sealed class FileTile(RunView run, SourceFile file) : Pressable
{
    public const double Cell = 9;
    public const double Pitch = 11;
    public const double Side = 6;

    private PointF64? _pressedAt;

    public SourceFile File => file;

    /// <summary>How many squares a row holds. The tile comes out about three times as wide as tall, so small files stay
    /// a strip and big ones a block.</summary>
    public int Columns
    {
        get;
    } =
        Math.Min(
            Math.Clamp((int)Math.Ceiling(Math.Sqrt(file.Mutants.Count * 3.2)), 6, 48),
            Math.Max(1, file.Mutants.Count));

    public int Rows => (file.Mutants.Count + Columns - 1) / Columns;

    /// <summary>Where the squares start, set as the tile is laid out.</summary>
    public double CellsTop
    {
        get; set;
    }

    public string Title
    {
        get;
    } = file.Name.EndsWith(".cs", StringComparison.Ordinal)
                                   || file.Name.EndsWith(".fs", StringComparison.Ordinal)
        ? file.Name[..^3]
        : file.Name;

    protected override bool TakesEnter => true;

    public void Follow() => run.Follow(file);

    protected override ControlRenderer GetRenderer(Skin skin) => FileTileLook.Default;

    protected override void OnPointerReleased(ref PointerEvent e)
    {
        _pressedAt = e.GetPosition(this);
        base.OnPointerReleased(ref e);
        _pressedAt = null;
    }

    protected override void OnPress()
    {
        if (_pressedAt is { } at && MutantAt(at) is { } mutant)
        {
            run.Open(mutant);
        }
        else
        {
            run.Open(file);
        }
    }

    private Mutant? MutantAt(PointF64 at)
    {
        var (x, y) = (at.X - Side, at.Y - CellsTop);
        if (x < 0 || y < 0 || x >= Columns * Pitch)
        {
            return null;
        }
        var index = ((int)(y / Pitch) * Columns) + (int)(x / Pitch);
        return index < file.Mutants.Count ? file.Mutants[index] : null;
    }

    protected override void Describe(ref Semantics semantics)
    {
        base.Describe(ref semantics);
        Follow();
        var tally = file.Tally;
        semantics.Role = Role.Button;
        semantics.Name = file.Path;
        semantics.Value = $"{tally.Decided} of {tally.Total} scored, {tally.Survived} survived";
        semantics.Actions |= SemanticActions.Press;
    }
}

internal sealed class FileTileLook : ControlRenderer<FileTile>
{
    private const double MinWidth = 132;
    private const double Top = 5;
    private const double Gap = 4;

    public static FileTileLook Default
    {
        get;
    } = new();

    public override SizeHints Measure(FileTile control, MeasureContext context)
    {
        var title = context.MeasureText("M", TextKind.Caption).Height;
        control.CellsTop = Top + title + Gap;
        var gap = FileTile.Pitch - FileTile.Cell;
        return new SizeHints(context.RoundUp(new SizeF64(
            Math.Max(MinWidth, (control.Columns * FileTile.Pitch) - gap + (2 * FileTile.Side)),
            control.CellsTop + (control.Rows * FileTile.Pitch) - gap + FileTile.Side)));
    }

    public override void Render(FileTile control, DrawContext context)
    {
        control.Follow();
        var palette = Palette.Of(context.Theme);
        var bounds = context.Bounds;
        context.Fill(bounds, 6, palette.Panel);
        context.Outline(bounds, 6, 1, control.IsHovered ? palette.Faint : palette.Line);
        DrawTitle(control, context, palette);
        for (var i = 0; i < control.File.Mutants.Count; i++)
        {
            DrawCell(control.File.Mutants[i], RectF64.FromSize(
                FileTile.Side + (i % control.Columns * FileTile.Pitch),
                control.CellsTop + (i / control.Columns * FileTile.Pitch), FileTile.Cell, FileTile.Cell), context, palette);
        }
    }

    private static void DrawCell(Mutant mutant, RectF64 cell, DrawContext context, Palette palette)
    {
        if (mutant.Running is not null)
        {
            using (context.Pulsing(Mark.Breath))
            {
                context.Fill(cell, 1.5, palette.Of(mutant));
            }
        }
        else if (mutant.Status == MutantStatus.NoCoverage)
        {
            context.Outline(cell, 1.5, 1, palette.NoCoverage);
        }
        else
        {
            context.Fill(cell, 1.5, palette.Of(mutant));
        }
    }

    private static void DrawTitle(FileTile control, DrawContext context, Palette palette)
    {
        Span<char> badge = stackalloc char[32];
        var (length, color) = WriteBadge(control.File.Tally, badge, palette);
        var width = context.MeasureText(badge[..length], TextKind.Caption).Width;
        var (right, height) = (context.Bounds.Right - FileTile.Side, control.CellsTop - Gap - Top);
        context.Text(badge[..length], RectF64.FromSize(right - width, Top, width, height), TextKind.Caption, color);
        context.Text(
            control.Title, new RectF64(FileTile.Side, Top, right - width - FileTile.Side, Top + height),
            TextKind.Caption, palette.Text);
    }

    /// <summary>What's left to do, and once nothing is, the worst that came of it: a tick only when the tests caught
    /// everything they could run.</summary>
    private static (int Length, ThemeColor Color) WriteBadge(Tally tally, Span<char> to, Palette palette)
    {
        int length;
        if (tally.Total == 0 || tally.Decided < tally.Total)
        {
            to.TryWrite($"{tally.Decided}/{tally.Total}", out length);
            return (length, palette.Dim);
        }
        if (tally.Survived > 0)
        {
            to.TryWrite($"{tally.Survived} ✗", out length);
            return (length, palette.Survived);
        }
        if (tally.NoCoverage > 0)
        {
            to.TryWrite($"{tally.NoCoverage} ○", out length);
            return (length, palette.Dim);
        }
        if (tally.Killed + tally.Timeout == 0)
        {
            to.TryWrite($"{tally.CompileError} !", out length);
            return (length, palette.CompileError);
        }
        to[0] = '✓';
        return (1, palette.Killed);
    }
}
