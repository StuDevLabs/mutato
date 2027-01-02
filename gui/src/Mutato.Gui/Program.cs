using System.Text;

using Mutato.Gui;
using Mutato.Gui.Views;

using XenoAtom.UI;
using XenoAtom.UI.Hosting;
using XenoAtom.UI.Sdl;

// A live window on a mutato run (docs/run-gui/PLAN.md). It only ever watches: closing it leaves the run alone, and the
// abort button writes `abort` on stdout, which mutato reads as a Ctrl-C.

var options = Options.Parse(args, static arg => Console.Error.WriteLine($"mutato-gui: ignoring {arg}"));
if (options.WantsHelp)
{
    Console.WriteLine(Options.Help);
    return;
}

var run = new RunView(options.IsInstant ? 0 : options.Speed, options.IsLive ? Abort : null, options.Show);
var info = new ApplicationInfo { AppId = "dev.mutato.gui", Name = "mutato" };
Application.Run(Desktop.Default, info, () =>
{
    if (options.IsLive)
    {
        Interrupt.Ignore();
    }
    FeedSource.Start(options, run.Inbox, TimeProvider.System);
    return MainWindow.Create(run);
});

static void Abort()
{
    try
    {
        using var output = Console.OpenStandardOutput();
        output.Write(Encoding.UTF8.GetBytes("abort\n"));
        output.Flush();
    }
    catch (IOException)
    {
        // mutato has gone: there's nothing left to abort, and the feed's end says so.
    }
}
