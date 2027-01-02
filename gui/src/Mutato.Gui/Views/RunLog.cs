using Mutato.Gui.Model;

using XenoAtom.Drawing;
using XenoAtom.UI;
using XenoAtom.UI.Controls;
using XenoAtom.UI.Hosting;
using XenoAtom.UI.Rendering;

namespace Mutato.Gui.Views;

/// <summary>The run's notes, in three depths. The status bar names the topics each stage had something to say about;
/// resting on a stage shows a card with a line per note; clicking it opens the log drawer with all of it.</summary>
internal static class RunLog
{
    /// <summary>The most notes a card lists, and the most continuation lines the drawer gives one note.</summary>
    private const int CardNotes = 9;
    private const int MoreLines = 40;
    private const double TopicWidth = 92;

    public static Visual CreateBar(RunView run) =>
        Ui.Ground(
            new If(
                () => run.Model.Notes.Count == 0,
                () => Ui.Line("notes from the run appear here", TextKind.BodySmall, static p => p.Faint)
                    .Margin(new InsetsF64(8, 4)),
                () => new HStack(
                    new If(
                        () => run.Model.Notes.Any(static n => n.Warn),
                        () => CreateGroup(
                            run, NoteFilter.Warnings,
                            new Icon(Icons.Warning) { Width = 14, Height = 14 }.Color(static () => Palette.Now.Timeout),
                            Ui.Line(
                                () => Show.Plural(run.Model.Notes.Count(static n => n.Warn), "warning"),
                                TextKind.BodySmall, static p => p.Timeout).Shrink(0))),
                    new ForEach<Stage, Stage>(
                        () => run.Model.Notes.Select(static n => n.Stage).Distinct().Order().ToArray(),
                        static s => s,
                        stage => CreateStage(run, stage.Value), new HStack { Spacing = 2, Shrink = 1 }),
                    Ui.Space(),
                    Ui.Bare(
                        new HStack(
                            Ui.Line("Run log", TextKind.BodySmall, static p => p.Text).Shrink(0),
                            Ui.Line(() => $"{run.Model.Notes.Count}", TextKind.Caption, static p => p.Dim).Shrink(0),
                            new Icon { Width = 12, Height = 12 }
                                .Data(() => run.Log.Value == NoteFilter.All ? Icons.ChevronDown : Icons.ChevronUp)
                                .Color(static () => Palette.Now.Dim))
                        { Spacing = 7 },
                        () => run.Toggle(NoteFilter.All), BareLook.Group)
                        .IsChecked(() => run.Log.Value == NoteFilter.All).Name("Run log: show the notes").Shrink(0))
                {
                    Spacing = 2,
                }).HorizontalAlignment(HorizontalAlignment.Stretch),
            new GroundLook(static p => p.Chrome) { Sides = new InsetsF64(0, 1, 0, 0) }, new InsetsF64(8, 3));

    private static Visual CreateStage(RunView run, Stage stage) =>
        CreateGroup(
            run, NoteFilter.Of(stage), Ui.Line($"{stage}", TextKind.BodySmall, static p => p.Text).Shrink(0),
            Ui.Line(
                () => string.Join(
                    " · ",
                    run.Model.Notes.Where(n => n.Stage == stage).Select(static n => n.Topic).Distinct()),
                TextKind.Caption, static p => p.Dim).Shrink(1)).Shrink(1);

    private static Button CreateGroup(RunView run, NoteFilter filter, params ReadOnlySpan<Visual> content)
    {
        var group = Ui.Bare(new HStack(content) { Spacing = 7 }, () => run.Toggle(filter), BareLook.Group)
            .IsChecked(() => run.Log.Value == filter).Name($"{filter.Label}: show the notes");
        Popup? card = null;
        var wait = new UITimer(TimeSpan.FromMilliseconds(120), () =>
        {
            card = new Popup(CreateCard(run, filter))
            {
                Side = PopupSide.Top,
                IsDismissedOutside = false,
                TakesKeyboard = false,
            };
            card.Open(group);
        });
        // The open drawer says more than the card would.
        return group.Watch(() => group.IsHovered && run.Log.Value is null, isResting =>
        {
            wait.Stop();
            card?.Close();
            if (isResting)
            {
                wait.Start();
            }
        });
    }

    private static VStack CreateCard(RunView run, NoteFilter filter)
    {
        Note[] Notes() => [.. run.Model.Notes.Where(filter.Takes)];

        return new VStack(
            Ui.Line(filter.Label, TextKind.Overline, static p => p.Dim),
            new ForEach<(Note Note, bool IsFirst), int>(
                () => Notes().Take(CardNotes).Select((n, i) => (n, i == 0 || Notes()[i - 1].Topic != n.Topic)),
                static n => n.Note.Index,
                note => new HStack(
                    Topic(() => note.Value.IsFirst ? note.Value.Note.Topic : "", () => note.Value.Note.Warn),
                    Ui.Prose(() => note.Value.Note.Head, static p => p.Text).Grow(1))
                { Spacing = 10 },
                new VStack { Spacing = 6 }),
            Ui.Line(
                () => Notes().Length is > CardNotes and var count
                    ? $"{count - CardNotes} more · click for all of it"
                    : "click for the detail",
                TextKind.BodySmall, static p => p.Dim))
        {
            Spacing = 9,
            Width = 440,
        };
    }

    private static TextBlock Topic(Func<string> topic, Func<bool> warns) =>
        Ui.Line(topic, TextKind.Caption, p => warns() ? p.Timeout : p.Dim).Width(static () => TopicWidth * Ui.TextScale);

    /// <summary>The run log over the status bar: each note with when it came, what it says and why.</summary>
    public static Visual CreateDrawer(RunView run) =>
        new If(() => run.Log.Value is not null, () =>
        {
            var notes = new BindableList<Note>();
            var list = new ListView<Note, int>(notes, static n => n.Index)
            {
                Name = "Run log",
                SelectionMode = SelectionMode.None,
                ItemContent = static (note, _) => CreateNote(note),
            }.Filter(() => run.Log.Value is { } filter ? filter.Takes : null);
            list.Use(new NoteListLook());
            list.Watch(() => run.Model.Notes.ToArray(), all => Update(notes, all));
            return new Drawer(Ui.Ground(
                new EdgeLayout()
                    .Top(new HStack(
                        Ui.Line(() => run.Log.Value?.Label, TextKind.LabelStrong, static p => p.Text),
                        Ui.Space(),
                        new Button("Close") { Kind = ButtonKind.Quiet, Name = "Close the run log" }
                            .Tooltip("Close the run log (Esc)").Click(() => run.Log.Value = null))
                        .Padding(new InsetsF64(14, 4, 8, 2)))
                    .Center(list),
                new GroundLook(static p => p.Panel) { Sides = new InsetsF64(0, 1, 0, 0) }));
        });

    /// <summary>Brings <paramref name="notes"/> in line with the model's, replacing only what differs.</summary>
    private static void Update(BindableList<Note> notes, Note[] all)
    {
        for (var i = 0; i < all.Length; i++)
        {
            if (i == notes.Count)
            {
                notes.Add(all[i]);
            }
            else if (!ReferenceEquals(notes[i], all[i]))
            {
                notes[i] = all[i];
            }
        }
    }

    private static HStack CreateNote(State<Note> note) =>
        new(
            Ui.Line(() => Show.Duration(note.Value.Ms), TextKind.Caption, static p => p.Faint)
                .Width(static () => 48 * Ui.TextScale),
            Topic(() => note.Value.Topic, () => note.Value.Warn),
            new VStack(
                Ui.Prose(() => note.Value.Head, static p => p.Text),
                new If(
                    () => note.Value.Rest.Length > 0, () => Ui.Prose(() => note.Value.Rest, static p => p.Dim)),
                new If(() => note.Value.More.Count > 0, () => Ui.Prose(() => More(note.Value), static p => p.Dim)))
            {
                Spacing = 2,
                Grow = 1,
            })
        {
            Spacing = 10,
        };

    private static string More(Note note)
    {
        var lines = string.Join('\n', note.More.Take(MoreLines));
        return note.More.Count > MoreLines
            ? $"{lines}\n… {note.More.Count - MoreLines} more lines, in the terminal"
            : lines;
    }
}

/// <summary>As high whatever it shows, and lower only where the window would have no room left for the map.</summary>
internal sealed class Drawer(Visual content) : Panel(content)
{
    private const double Highest = 230;

    protected override SizeHints OnMeasure(MeasureContext context) =>
        new(context.RoundUp(new SizeF64(0, Math.Min(Highest, context.Constraints.MaxHeight * .6))))
        {
            GrowX = 1,
            ShrinkY = 1
        };

    protected override void OnArrange(ArrangeContext context) =>
        context.Arrange(content, context.Bounds, HorizontalAlignment.Stretch, VerticalAlignment.Stretch);

    protected override void OnRender(DrawContext context) => context.Draw(content);
}

/// <summary>The drawer's list, its notes in line with the title over them.</summary>
internal sealed class NoteListLook : TimbreListView
{
    protected override InsetsF64 Padding => new(6, 0, 6, 8);
}
