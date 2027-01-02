using Mutato.Gui.Model;
using Mutato.Gui.Views;

using XenoAtom.UI.Hosting;
using XenoAtom.UI.Testing;

namespace Mutato.Gui.Tests;

/// <summary>The window over a run, without a screen.</summary>
internal sealed class WindowTest : IDisposable
{
    public WindowTest(RunView? run = null, bool hasMotion = false)
    {
        Run = run ?? CreateRun();
        App = new TestApplication(
            () => MainWindow.Create(Run),
            new TestOptions
            {
                Features = new TestOptions().Features | PlatformFeatures.WindowParts,
                HasMotion = hasMotion,
            });
    }

    public RunView Run
    {
        get;
    }

    /// <summary>A run that colours code as a file opens, so a picture never depends on another thread.</summary>
    public static RunView CreateRun() => new() { ReadColors = static file => Task.FromResult(Highlighter.Read(file)) };

    public TestApplication App
    {
        get;
    }

    public static WindowTest OfDemo(int mutants, double untilMs = double.PositiveInfinity)
    {
        var test = new WindowTest();
        test.Run.Inbox.Fill(DemoRun.Lines(mutants), pace: null, untilMs);
        test.Settle();
        return test;
    }

    public static WindowTest OfRecorded(string name)
    {
        var test = new WindowTest();
        using var reader = File.OpenText(Path.Combine(AppContext.BaseDirectory, "feeds", name));
        test.Run.Inbox.Fill(reader);
        test.Settle();
        return test;
    }

    public void Feed(string lines)
    {
        foreach (var line in lines.Split('\n'))
        {
            Run.Inbox.Add(Model.Feed.Parse(line)!.Value);
        }
        Settle();
    }

    /// <summary>Lets the next frame take what the feed delivered.</summary>
    public void Settle() => App.Advance(TimeSpan.FromMilliseconds(40));

    public void Dispose() => App.Dispose();
}
