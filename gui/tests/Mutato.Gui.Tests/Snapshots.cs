using XenoAtom.Drawing;
using XenoAtom.UI;
using XenoAtom.UI.Testing;

namespace Mutato.Gui.Tests;

/// <summary>Pictures of the window for a person to look at, written to <c>gui/snapshots</c>.</summary>
public sealed class Snapshots
{
    [Test]
    [Explicit]
    [NotInParallel]
    [Arguments("dark")]
    [Arguments("light")]
    [Arguments("contrast")]
    [Arguments("large-text")]
    [Arguments("small")]
    public void Draw(string look)
    {
        DrawDemo(look);
        using var real = WindowTest.OfRecorded("html2markdown.feed.jsonl");
        Prepare(real, look);
        Save(real, $"real-{look}");
        real.App.Run(() => real.Run.Open(real.Run.Files.First(static f => f.Name == "MarkdownTableTagRenderer.cs")));
        real.App.Turn();
        Save(real, $"real-file-{look}");
    }

    private static void DrawDemo(string look)
    {
        using var demo = WindowTest.OfDemo(600, untilMs: 16_000);
        Prepare(demo, look);
        Save(demo, $"map-{look}");

        demo.App.Run(() => demo.Run.Open(demo.Run.Files.First(static f => f.Name == "HedgingValidator.cs")));
        demo.App.Turn();
        Save(demo, $"file-{look}");
        demo.App.Run(() => demo.Run.Toggle(NoteFilter.All));
        demo.App.Turn();
        Save(demo, $"log-{look}");
    }

    private static void Prepare(WindowTest test, string look)
    {
        test.App.System.IsDark = look != "light";
        test.App.Resize(look == "small" ? new SizeF64(720, 480) : new SizeF64(1280, 820));
        if (look == "contrast")
        {
            test.App.Run(() => Application.Current.Use(Theme.Marcato));
        }
        test.App.System.TextScale = look == "large-text" ? 2 : 1;
        test.App.Turn();
    }

    private static void Save(WindowTest test, string name)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "../../../../../snapshots");
        Directory.CreateDirectory(folder);
        test.App.Capture(new CaptureOptions { Scale = 2 }).Save(Path.Combine(folder, $"{name}.png"));
    }
}
