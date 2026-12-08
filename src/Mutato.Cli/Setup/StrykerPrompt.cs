using XenoAtom.Ansi;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Input;

namespace Mutato.Cli.Setup;

/// <summary>
/// `mutato init`'s "import this Stryker config?" question: the same inline <c>Terminal.Live</c>
/// list as <see cref="ProjectPicker"/> (arrow keys, enter, esc), with two rows — import or skip —
/// under a preview of exactly what would be carried over and what wouldn't. Interactive only;
/// init never calls it without a keyboard on the other end.
/// </summary>
internal static class StrykerPrompt
{
    public enum Answer
    {
        Import,
        Skip,
        Abort
    }

    // Control bytes the live host delivers as characters rather than as named keys.
    const char Etx = '\u0003'; // Ctrl-C

    public static Answer Ask(string configRel, StrykerImport.Mapping mapping)
    {
        string[] options = ["import", "skip"];
        var selected = 0;
        var body = new VStack { AutoFocus = true };

        void Line(string markup) => body.Children.Add(new Markup(markup));

        void Render()
        {
            body.Children.Clear();
            Line($"[bold cyan]mutato[/] [dim]·[/] [bold]import {AnsiMarkup.Escape(Path.GetFileName(configRel))}?[/]");
            Line(
                $"  [dim]found {AnsiMarkup.Escape(configRel)} — these settings carry over into .mutato/config.json:[/]");
            foreach (var i in mapping.Imported)
            {
                Line($"     {AnsiMarkup.Escape(i)}");
            }
            if (mapping.NotImported.Count > 0)
            {
                Line(
                    $"  [dim]not imported: {AnsiMarkup.Escape(string.Join(", ", mapping.NotImported.Select(d => d.Key).Distinct()))}[/]");
            }
            Line("");
            for (var i = 0; i < options.Length; i++)
            {
                Line(i == selected ? $"   [cyan]❯[/] [bold cyan]{options[i]}[/]" : $"     {options[i]}");
            }
            Line("");
            Line("  [dim]↑↓ move · enter select · y/n · esc skip[/]");
        }

        Render();

        Answer? result = null;
        body.KeyDown((_, e) =>
        {
            switch (e.Key)
            {
                case TerminalKey.Up or TerminalKey.Down:
                    selected = 1 - selected;
                    Render();
                    break;
                case TerminalKey.Enter:
                    result = selected == 0 ? Answer.Import : Answer.Skip;
                    break;
                case TerminalKey.Escape:
                    result = Answer.Skip;
                    break;
                default:
                    // Raw mode (ISIG off): Ctrl-C arrives as a key, and means "stop init", as it
                    // does in the picker — not "skip the import and carry on".
                    if (e.Modifiers.HasFlag(TerminalModifiers.Ctrl) && e.Char is 'c' or Etx)
                    {
                        result = Answer.Abort;
                    }
                    else if (e.Char is 'y' or 'Y')
                    {
                        result = Answer.Import;
                    }
                    else if (e.Char is 'n' or 'N')
                    {
                        result = Answer.Skip;
                    }
                    break;
            }
            e.Handled = true;
        });

        var focused = false;
        Terminal.Live(
            body,
            ctx =>
            {
                if (!focused)
                {
                    focused = true;
                    ctx.App.Focus(body);
                }
                return result is null ? TerminalLoopResult.Continue : TerminalLoopResult.Stop;
            },
            new TerminalLiveOptions { UpdateWaitDuration = TimeSpan.FromMilliseconds(33) });

        return result ?? Answer.Skip;
    }
}
