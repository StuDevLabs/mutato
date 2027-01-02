using XenoAtom.UI;
using XenoAtom.UI.Controls;
using XenoAtom.UI.Input;

namespace Mutato.Gui.Views;

internal static class MainWindow
{
    public static Window Create(RunView run)
    {
        run.ApplyAppearance();
        var window = new Window("mutato")
        {
            Width = 1280,
            Height = 820,
            MinWidth = 720,
            MinHeight = 480,
            TitleBar = Header.CreateTitleBar(run),
            Content = new EdgeLayout()
                .Top(Header.Create(run))
                // The bar keeps its place in a window with too little room for both.
                .Bottom(new EdgeLayout().Bottom(RunLog.CreateBar(run)).Center(RunLog.CreateDrawer(run)))
                .Right(Sidebar.Create(run))
                // The map stays as it was left behind an open file, scrolled to the same place.
                .Center(new If(
                    () => run.File is null,
                    () => MutantMap.Create(run),
                    () => new ComputedVisual(() => run.File is { } file ? SourceView.Create(run, file) : new ZStack()))
                {
                    KeepsContent = true,
                    ClipToBounds = true,
                }),
        }.Background(static () => Palette.Now.Background);
        window.OnKeyDown((_, ref e) =>
        {
            if (e.Key != Key.Escape)
            {
                return;
            }
            if (run.Log.Value is not null)
            {
                run.Log.Value = null;
                e.IsHandled = true;
            }
            else if (run.File is not null)
            {
                run.OpenMap();
                e.IsHandled = true;
            }
        });
        run.Attach(window);
        return window;
    }
}
