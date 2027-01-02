using Mutato.Gui.Model;

using XenoAtom.Drawing;
using XenoAtom.UI;
using XenoAtom.UI.Controls;
using XenoAtom.UI.Text;

namespace Mutato.Gui.Views;

/// <summary>A file's source with its mutants in place: a square per mutant in the gutter, each mutated span underlined
/// in its status colour, and the selected snippet's mutations opened under its line.</summary>
internal static class SourceView
{
    public static Visual Create(RunView run, SourceFile file) =>
        new EdgeLayout()
            .Top(CreateCrumbs(run, file))
            .Center(Ui.Ground(
                file.IsUnmapped ? CreateUnmapped(run, file) : new SourcePage(run, file).CreateList(),
                new GroundLook(static p => p.CodeBackground) { Radius = 6 }, new InsetsF64(1))
                .Margin(new InsetsF64(14, 0, 14, 14)));

    private static HStack CreateCrumbs(RunView run, SourceFile file) =>
        new(
            new Button("← map") { Name = "Back to the map" }.Click(run.OpenMap),
            new HStack(
                Ui.Line(file.Dir, TextKind.Caption, static p => p.Dim),
                Ui.Line(file.Name, TextKind.Caption, static p => p.Text)),
            Ui.Space(),
            Ui.Line(
                () =>
                {
                    run.Follow(file);
                    var tally = file.Tally;
                    return $"{tally.Killed} killed · {tally.Survived} survived · {tally.Timeout} timeout · "
                        + $"{tally.NoCoverage} no coverage";
                },
                TextKind.Caption, static p => p.Dim))
        {
            Spacing = 10,
            Padding = new InsetsF64(14, 2, 14, 8),
        };

    /// <summary>Mutants with no source mapping: a list of where they are, since there are no lines to put them on.
    /// </summary>
    private static Visual CreateUnmapped(RunView run, SourceFile file) =>
        new EdgeLayout()
            .Top(Ui.Line("These mutants have no source position (IL-level).", TextKind.LabelStrong, static p => p.Dim)
                .Margin(new InsetsF64(10, 8)))
            .Center(new ListView<Mutant, long>([.. file.Mutants], static m => m.Id)
            {
                Name = "Mutants",
                SelectionMode = SelectionMode.None,
                ItemContent = (item, _) => Ui.Bare(
                    new HStack(
                        MutantMark(run, item.Value),
                        Ui.Line($"#{item.Value.Id}", TextKind.Code, static p => p.Dim),
                        Ui.Line(item.Value.Location ?? "", TextKind.Code, static p => p.Text),
                        Ui.Space(),
                        Ui.Line($"{item.Value.Op} · {item.Value.Symbol}", TextKind.Caption, static p => p.Dim))
                    {
                        Spacing = 10,
                    },
                    () => run.Select(item.Value), new BareLook(new InsetsF64(10, 2), HorizontalAlignment.Stretch))
                    .IsChecked(() => run.Selected == item.Value).HorizontalAlignment(HorizontalAlignment.Stretch),
            }.Use(new CodeListLook()).Use(new CodeRowLook()));

    public static Visual MutantMark(RunView run, Mutant mutant) =>
        new Mark(
            SourceLine.MarkSize,
            p =>
            {
                run.Follow(mutant.File);
                return p.Of(mutant);
            },
            () => mutant.Running is not null);
}

/// <summary>An open file: its lines as rows, what each of them covers, and the colours of its code once they're read.
/// </summary>
internal sealed class SourcePage
{
    /// <summary>The row that isn't a line: the selected snippet's mutations.</summary>
    private const int Mutations = -1;

    /// <summary>How many lines stay above a mutant that was scrolled to.</summary>
    private const int LinesAbove = 7;

    private readonly Dictionary<int, IReadOnlyList<Snippet>> _snippets = [];
    private readonly State<IReadOnlyList<TextColorSpan>[]?> _colors = new(null);
    private readonly BindableList<int> _rows;
    private readonly ListView<int, int> _list;

    public SourcePage(RunView run, SourceFile file)
    {
        (Run, File) = (run, file);
        _rows = [.. Enumerable.Range(1, file.LineCount)];
        _list = new ListView<int, int>(_rows, static line => line)
        {
            Name = file.Path,
            SelectionMode = SelectionMode.None,
            ItemContent = (row, _) => new If(
                () => row.Value == Mutations, () => new MutationList(this), () => new SourceLine(this, row)),
        };
    }

    public RunView Run
    {
        get;
    }

    /// <summary>How high a line of code is, once one has been measured.</summary>
    public double LineHeight
    {
        get; set;
    }

    public SourceFile File
    {
        get;
    }

    /// <summary>The gutter's width, the same on every line so the source columns line up: room for the busiest line's
    /// marks, and never less than five take.</summary>
    public double GutterWidth => Math.Max(5, File.WidestLine) * SourceLine.MarkPitch + 1;

    public Visual CreateList()
    {
        _list.Use(new CodeListLook()).Use(new CodeRowLook());
        _list.OnActivated(e =>
        {
            if (File.MutantsOn(e.Value) is [var first, ..])
            {
                Run.Select(first);
            }
        });
        _list.Watch(() => Run.Selected, ShowMutations)
            .Watch(() => (Run.Openings, _list.ScrollPart.Viewport.Height), now => Reveal(now.Height));
        ReadColors();
        return _list;
    }

    public IReadOnlyList<Snippet> SnippetsOn(int line)
    {
        if (!_snippets.TryGetValue(line, out var snippets))
        {
            _snippets[line] = snippets = Snippet.On(File, line);
        }
        return snippets;
    }

    public IReadOnlyList<TextSpan>? ColorsOf(int line)
    {
        var text = File.Line(line);
        if (_colors.Value is not { } colors || line < 1 || line > colors.Length)
        {
            return null;
        }
        var palette = Palette.Now;
        return
        [
            .. colors[line - 1].Select(part => new TextSpan(part.Start, part.Length)
            {
                Color = part.Kind switch
                {
                    TextColorKind.Keyword or TextColorKind.Directive => palette.Keyword,
                    TextColorKind.String => palette.String,
                    TextColorKind.Number => palette.Number,
                    TextColorKind.Comment or TextColorKind.CommentTag => palette.Comment,
                    TextColorKind.Type => palette.Type,
                    // The grammar names variables and functions alike; only what's called is worth a colour.
                    TextColorKind.Name when part.End < text.Length && text[part.End] == '(' => palette.Name,
                    _ => palette.CodeText,
                },
            }),
        ];
    }

    /// <summary>A click on a snippet: selects the innermost mutation there, then steps outwards, then closes.</summary>
    public void Step(Snippet snippet, int line)
    {
        var next = snippet.Step(Run.Selected);
        Run.Select(next);
        // The mutations open under the span's first line, which a long span may have scrolled away.
        if (next is not null && next.FirstLine != line)
        {
            _list.ScrollTo(Math.Max(0, next.FirstLine - 1), Motion.Eighth);
        }
    }

    private async void ReadColors() => _colors.Value = await Run.ReadColors(File);

    /// <summary>Moves the mutations' row under the line <paramref name="selected"/> starts on.</summary>
    private void ShowMutations(Mutant? selected)
    {
        var line = selected?.File == File && selected.FirstLine > 0 ? Math.Min(selected.FirstLine, File.LineCount) : 0;
        var now = _rows.IndexOf(Mutations);
        if (now == line && line > 0)
        {
            return;
        }
        if (now >= 0)
        {
            _rows.RemoveAt(now);
        }
        if (line > 0)
        {
            _rows.Insert(line, Mutations);
        }
    }

    /// <summary>Scrolls to the selected mutant with some lines above it for context. The list scrolls no further than
    /// showing a row takes, so a mutant below asks for the row that leaves those lines above it.</summary>
    private void Reveal(double height)
    {
        if (height <= 0 || LineHeight <= 0 || Run.Selected is not { FirstLine: > 0 } selected || selected.File != File)
        {
            return;
        }
        var line = Math.Min(selected.FirstLine, File.LineCount);
        var first = Math.Max(0, line - 1 - LinesAbove);
        if (first * LineHeight < _list.ScrollPart.Offset.Y)
        {
            _list.ScrollTo(first, Motion.None);
            return;
        }
        // The mutations' row is as high as a line for each of them, one for the original, and its edges.
        var mutations = File.Mutants.Count(m => m.Span == selected.Span) + 2;
        var below = (int)(height / LineHeight) - LinesAbove - mutations;
        _list.ScrollTo(Math.Min(line + Math.Max(0, below), _rows.Count - 1), Motion.None);
    }
}
