using Mutato.Gui.Model;
using Mutato.Gui.Views;

using XenoAtom.Drawing;
using XenoAtom.UI;
using XenoAtom.UI.Accessibility;
using XenoAtom.UI.Controls;
using XenoAtom.UI.Input;
using XenoAtom.UI.Testing;

namespace Mutato.Gui.Tests;

/// <summary>The window used the way a person would, by pointer and keyboard.</summary>
public sealed class WindowTests
{
    /// <summary><c>a + b</c> has two mutants on the same span; <c>a + b &gt; 0</c> around it has one.</summary>
    private const string NestedSpans =
        """
        {"ev":"hello","ms":0,"schema":1,"version":"0","title":"t","lanes":1,"cold_slots":0}
        {"ev":"catalog","ms":1,"root":"/r","files":[{"path":"A.cs","lang":"csharp","text":"class A\n  x = a + b > 0;\n"}],"mutants":[{"id":1,"file":0,"span":[2,7,2,12],"op":"Arithmetic","symbol":"+ -> -","replacement":"a - b","route":"warm","data":false},{"id":2,"file":0,"span":[2,7,2,12],"op":"Arithmetic","symbol":"+ -> *","replacement":"a * b","route":"warm","data":false},{"id":3,"file":0,"span":[2,7,2,16],"op":"Relational","symbol":"> -> >=","replacement":"a + b >= 0","route":"warm","data":false}]}
        """;

    private static FileTile TileOf(WindowTest test, int file) => TileNode(test, file).Visual;

    private static TestNode<FileTile> TileNode(WindowTest test, int file) =>
        test.App.Find<FileTile>(tile => tile.File == test.Run.Files[file]);

    private static void Click(WindowTest test, TestNode node, double x, double y)
    {
        node.Hover(new PointF64(x, y));
        test.App.PointerDown();
        test.App.PointerUp();
        test.App.Turn();
    }

    private static void ClickSnippet(WindowTest test, int line, int snippet)
    {
        var node = test.App.Find<SourceLine>(l => l.Line == line);
        var place = node.Visual.PlaceOf(snippet, 0, 10);
        Click(test, node, place.Left + 2, 5);
    }

    private static long[] ListedMutants(WindowTest test) =>
        [.. test.App.FindAll(
                    Role.ToggleButton,
                    static n => n.Name?.StartsWith("Mutant ", StringComparison.Ordinal) == true)
                .Select(static n => long.Parse(n.Name!["Mutant ".Length..].Split(':')[0]))];

    [Test]
    public async Task Clicking_a_tiles_name_opens_its_file_and_back_returns_to_the_map()
    {
        using var test = WindowTest.OfDemo(300, untilMs: 15_000);

        Click(test, TileNode(test, 0), 20, 8);
        await Assert.That(test.Run.File).IsSameReferenceAs(test.Run.Files[0]);
        await Assert.That(test.App.Exists<SourceLine>()).IsTrue();

        test.App.Find(Role.Button, "Back to the map").Click();
        await Assert.That(test.Run.File).IsNull();
        await Assert.That(test.App.Exists<FileTile>()).IsTrue();
    }

    [Test]
    public async Task Clicking_a_square_selects_its_mutant()
    {
        using var test = WindowTest.OfDemo(300, untilMs: 15_000);

        // The second square on the first row.
        var tile = TileNode(test, 2);
        Click(test, tile, FileTile.Side + FileTile.Pitch + 4, TileOf(test, 2).CellsTop + 4);

        var mutant = test.Run.Files[2].Mutants[1];
        await Assert.That(test.Run.Selected).IsSameReferenceAs(mutant);
        await Assert.That(test.Run.File).IsSameReferenceAs(test.Run.Files[2]);
        await Assert.That(ListedMutants(test)).Contains(mutant.Id);
    }

    [Test]
    public async Task The_arrows_and_Enter_open_a_tile()
    {
        using var test = WindowTest.OfDemo(300, untilMs: 15_000);
        // Two files of one folder: the arrows stay in it, and Tab goes to the next.
        var folder = test.Run.Files.GroupBy(static f => f.Dir).First(static g => g.Count() > 1).ToArray();
        test.App.Find<FileTile>(tile => tile.File == folder[0]).Focus();

        test.App.PressKey(Key.Right);
        test.App.PressKey(Key.Enter);

        await Assert.That(test.Run.File).IsSameReferenceAs(folder[1]);
    }

    [Test]
    public async Task Every_stage_of_a_run_draws()
    {
        using var test = new WindowTest();
        var nextMs = 0.0;
        foreach (var line in DemoRun.Lines(400))
        {
            if (line.Ms > nextMs)
            {
                test.Settle();
                nextMs = line.Ms + 250;
            }
            test.Run.Inbox.Add(line);
        }
        test.Settle();

        await Assert.That(test.Run.Model.ExitCode).IsEqualTo(0);
        await Assert.That(test.App.Find("score").Name).EndsWith("%");
    }

    [Test]
    [Arguments("dark")]
    [Arguments("light")]
    [Arguments("contrast")]
    [Arguments("large text")]
    [Arguments("smallest window")]
    public async Task An_opened_file_shows_the_line_of_its_mutant(string look)
    {
        using var test = WindowTest.OfDemo(600);
        test.App.System.IsDark = look != "light";
        test.App.System.IsHighContrast = look == "contrast";
        test.App.System.TextScale = look == "large text" ? 2 : 1;
        if (look == "smallest window")
        {
            test.App.Resize(new SizeF64(720, 480));
        }
        // The one that's furthest down is the one that needs scrolling to.
        var mutant = test.Run.Files.SelectMany(static f => f.Mutants).MaxBy(static m => m.FirstLine)!;

        test.App.Run(() => test.Run.Open(mutant));
        test.App.Turn();

        var viewport = test.App.Find<ListView<int, int>>().Bounds;
        var line = test.App.Find<SourceLine>(l => l.Line == mutant.FirstLine).Bounds;
        await Assert.That(line.Top).IsGreaterThanOrEqualTo(viewport.Top);
        await Assert.That(line.Bottom).IsLessThanOrEqualTo(viewport.Bottom);
        await Assert.That(test.App.Find<MutationList>().Bounds.Bottom).IsLessThanOrEqualTo(viewport.Bottom);
    }

    [Test]
    public async Task Clicking_a_snippet_opens_its_mutations_then_steps_out_then_closes()
    {
        using var test = new WindowTest();
        test.Feed(NestedSpans);
        test.App.Run(() => test.Run.Open(test.Run.Files[0]));
        test.App.Turn();
        await Assert.That(test.Run.Selected).IsNull();

        ClickSnippet(test, line: 2, snippet: 0);
        await Assert.That(test.Run.Selected?.Id).IsEqualTo(1);
        await Assert.That(ListedMutants(test)).IsEquivalentTo([1L, 2L]);

        test
            .App
            .Find(Role.ToggleButton, static n => n.Name?.StartsWith("Mutant 2:", StringComparison.Ordinal) == true)
            .Click();
        await Assert.That(test.Run.Selected?.Id).IsEqualTo(2);

        ClickSnippet(test, line: 2, snippet: 0);
        await Assert.That(test.Run.Selected?.Id).IsEqualTo(3).Because("a second click steps out");
        ClickSnippet(test, line: 2, snippet: 0);
        await Assert.That(test.Run.Selected).IsNull().Because("past the outermost, it closes");
        await Assert.That(ListedMutants(test)).IsEmpty();

        ClickSnippet(test, line: 2, snippet: 1);
        await Assert.That(test.Run.Selected?.Id).IsEqualTo(3).Because("only the outer span covers the rest of it");
    }

    [Test]
    public async Task Clicking_a_mark_in_the_gutter_selects_its_mutant()
    {
        using var test = new WindowTest();
        test.Feed(NestedSpans);
        test.App.Run(() => test.Run.Open(test.Run.Files[0]));
        test.App.Turn();

        var line = test.App.Find<SourceLine>(static l => l.Line == 2);
        Click(test, line, 44 + SourceLine.MarkPitch + 5, line.Bounds.Height / 2);

        await Assert.That(test.Run.Selected).IsSameReferenceAs(test.Run.Files[0].MutantsOn(2)[1]);
    }

    [Test]
    public async Task The_appearance_follows_the_system_until_the_switch_picks_one()
    {
        using var test = WindowTest.OfDemo(100);

        bool IsDark() => test.App.Application.Theme.Mode == ThemeMode.Dark;

        test.App.System.IsDark = true;
        test.App.Turn();
        await Assert.That(IsDark()).IsTrue();
        test.App.System.IsDark = false;
        test.App.Turn();
        await Assert.That(IsDark()).IsFalse();

        test.App.Find(Role.Button, "Appearance: system").Click();
        await Assert.That(IsDark()).IsFalse();
        test.App.Find(Role.Button, "Appearance: light").Click();
        await Assert.That(IsDark()).IsTrue().Because("dark was picked though the system is light");
        test.App.Find(Role.Button, "Appearance: dark").Click();
        await Assert.That(IsDark()).IsFalse().Because("it's the system's again");
    }

    [Test]
    public async Task The_status_bar_shows_a_card_on_hover_and_the_log_on_a_click()
    {
        using var test = new WindowTest();
        test.Feed(
            """
            {"ev":"note","ms":1,"text":"  build up-to-date in 1.3s — reused X.dll"}
            {"ev":"phase","ms":2,"name":"sweep","state":"start"}
            {"ev":"note","ms":3,"text":"  ! lane 3: worker recycled","warn":true}
            """);

        TestNode Group(string label) => test.App.Find(Role.ToggleButton, $"{label}: show the notes");

        bool HasCard() => test.App.Exists(Role.Text, static n => n.Name == "click for the detail");

        await Assert.That(Group("Warnings").IsVisible).IsTrue();
        await Assert.That(test.App.Exists(Role.ToggleButton, "Report: show the notes")).IsFalse();

        Group("Setup").Hover();
        test.App.Advance(TimeSpan.FromMilliseconds(500));
        await Assert.That(HasCard()).IsTrue();

        Group("Setup").Click();
        test.App.Advance(TimeSpan.FromMilliseconds(500));
        await Assert.That(test.Run.Log.Value).IsEqualTo(NoteFilter.Of(Stage.Setup));
        await Assert.That(HasCard()).IsFalse().Because("the open log says more");
        await Assert.That(test.App.FindAll(Role.ListItem).Count).IsEqualTo(1);

        Group("Sweep").Click();
        await Assert.That(test.Run.Log.Value).IsEqualTo(NoteFilter.Of(Stage.Sweep));
        Group("Sweep").Click();
        await Assert.That(test.Run.Log.Value).IsNull();
    }

    [Test]
    public async Task Escape_closes_the_log_and_then_the_file()
    {
        using var test = WindowTest.OfDemo(300);
        test.App.Run(() => test.Run.Open(test.Run.Files[0]));
        test.App.Run(() => test.Run.Toggle(NoteFilter.All));
        test.App.Turn();

        test.App.PressKey(Key.Escape);
        await Assert.That(test.Run.Log.Value).IsNull();
        await Assert.That(test.Run.File).IsNotNull();

        test.App.PressKey(Key.Escape);
        await Assert.That(test.Run.File).IsNull();
    }

    [Test]
    public async Task The_abort_button_asks_again_harder_and_goes_when_the_run_is_over()
    {
        var aborts = 0;
        using var test = new WindowTest(new RunView(speed: 1, abort: () => aborts++));
        test.Feed(NestedSpans);

        test.App.Find(Role.Button, "Abort run").Click();
        await Assert.That(aborts).IsEqualTo(1);
        test.App.Find(Role.Button, "Kill now").Click();
        await Assert.That(aborts).IsEqualTo(2);

        test.Feed("""{"ev":"end","ms":9,"exit_code":130}""");
        await Assert.That(test.App.Exists(Role.Button, "Kill now")).IsFalse();
    }

    [Test]
    public async Task The_clock_runs_between_two_lines_of_a_live_feed_and_stops_with_it()
    {
        using var test = new WindowTest(new RunView(speed: 1));
        test.Feed(NestedSpans);

        test.App.Advance(TimeSpan.FromSeconds(5));
        await Assert.That(test.Run.NowMs).IsBetween(4_800, 5_300);

        test.Feed("""{"ev":"end","ms":6000,"exit_code":0}""");
        test.App.Advance(TimeSpan.FromSeconds(5));
        await Assert.That(test.Run.NowMs).IsEqualTo(6_000);
    }

    [Test]
    public async Task The_file_asked_for_opens_once_the_catalog_names_it()
    {
        using var test = new WindowTest(new RunView(show: "A.c"));
        await Assert.That(test.Run.File).IsNull();

        test.Feed(NestedSpans);

        await Assert.That(test.Run.File?.Path).IsEqualTo("A.cs");
        await Assert.That(test.Run.Selected?.Id).IsEqualTo(1);
    }

    /// <summary>Clicks, drags, types, resizes and lets time go by at random; what's left must draw as a new window would.
    /// </summary>
    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public void Using_it_at_random_breaks_nothing(int seed) =>
        TestApplication.Explore(
            static () =>
            {
                var run = WindowTest.CreateRun();
                run.Inbox.Fill(DemoRun.Lines(120), pace: null, untilMs: 12_000);
                return MainWindow.Create(run);
            }, seed, actions: 60);
}
