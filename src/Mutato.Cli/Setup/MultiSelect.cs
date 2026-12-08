using XenoAtom.Ansi;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Input;

namespace Mutato.Cli.Setup;

/// <summary>
/// `mutato init`'s checklist (ADR 0002): the targets to mutate, then the suites to run them with. A sibling of
/// <see cref="ProjectPicker"/>'s single-select, on the same inline <c>Terminal.Live</c> region and for the same reason
/// (the library's prompts need a fullscreen app). Space toggles the highlighted row, <c>a</c> / <c>n</c> check all / none,
/// typing filters, enter accepts, esc cancels.
/// <para>
/// <c>a</c> and <c>n</c> are commands only while no filter is typed, so a filter can't start with either letter
/// unless it is opened with <c>/</c> first; inside a filter every letter is the filter's.
/// </para>
/// <para>
/// The state and its keys are this class; <see cref="Show"/> only draws it and feeds it keys, so the behaviour is tested
/// without a terminal.
/// </para>
/// </summary>
internal sealed class MultiSelect
{
    /// <summary>A row: the name shown, the dim text after it, and the path spelled out under the list.</summary>
    public sealed record Item(string Name, string Detail, string Path);

    // Rows visible at once; beyond this the list scrolls, as ProjectPicker's does.
    const int Window = 10;
    const int MarkerWidth = 7; // "   ❯ ◉ "
    const int ColumnGap = 2;
    const int MinColumn = 12;

    const char Etx = '\u0003'; // Ctrl-C
    const char Del = '\u007f'; // backspace, on terminals that don't name it

    readonly Func<IReadOnlyList<int>, string?> _validate;
    readonly HashSet<int> _checked;
    List<int> _view;

    public MultiSelect(IReadOnlyList<Item> items, IEnumerable<int> initiallyChecked,
        Func<IReadOnlyList<int>, string?>? validate = null)
    {
        Items = items;
        _checked = [.. initiallyChecked];
        _view = [.. Enumerable.Range(0, items.Count)];
        _validate = validate ?? (c => c.Count == 0 ? "check at least one" : null);
    }

    public IReadOnlyList<Item> Items
    {
        get;
    }

    /// <summary>The checked rows, as indexes into <see cref="Items"/>, in list order.</summary>
    public IReadOnlyList<int> Checked => [.. Enumerable.Range(0, Items.Count).Where(_checked.Contains)];

    /// <summary>The rows the filter lets through, as indexes into <see cref="Items"/>.</summary>
    public IReadOnlyList<int> View => _view;

    /// <summary>The highlighted row, as an index into <see cref="View"/>.</summary>
    public int Cursor
    {
        get; private set;
    }

    public string Filter
    {
        get; private set;
    } = "";

    /// <summary>Typing goes to the filter: one is typed, or <c>/</c> opened an empty one.</summary>
    public bool Filtering
    {
        get; private set;
    }

    /// <summary>Why the last enter was refused, until the next key.</summary>
    public string? Problem
    {
        get; private set;
    }

    public bool IsChecked(int item) => _checked.Contains(item);

    public void Move(int delta)
    {
        if (_view.Count == 0)
        {
            return;
        }
        Cursor = Math.Abs(delta) == 1
            ? (Cursor + delta + _view.Count) % _view.Count // wrap on single steps
            : Math.Clamp(Cursor + delta, 0, _view.Count - 1); // clamp on page jumps
    }

    public void Home() => Cursor = 0;

    public void End() => Cursor = Math.Max(0, _view.Count - 1);

    public void Toggle()
    {
        if (_view.Count > 0 && !_checked.Remove(_view[Cursor]))
        {
            _checked.Add(_view[Cursor]);
        }
    }

    /// <summary>Check every row the filter shows.</summary>
    public void CheckAll() => _checked.UnionWith(_view);

    /// <summary>Uncheck every row the filter shows.</summary>
    public void CheckNone() => _checked.ExceptWith(_view);

    /// <summary>A printable key: space toggles; with no filter open <c>a</c> / <c>n</c> check all / none and <c>/</c>
    /// opens one; anything else is typed into the filter.</summary>
    public void Char(char c)
    {
        Problem = null;
        if (c == ' ')
        {
            Toggle();
        }
        else if (!Filtering && c is 'a' or 'n')
        {
            if (c == 'a')
            {
                CheckAll();
            }
            else
            {
                CheckNone();
            }
        }
        else if (!Filtering && c == '/')
        {
            Filtering = true;
        }
        else if (c > ' ')
        {
            Filtering = true;
            Filter += c;
            Refilter();
        }
    }

    public void Backspace()
    {
        Problem = null;
        if (Filter.Length > 0)
        {
            Filter = Filter[..^1];
            Refilter();
        }
        Filtering = Filter.Length > 0;
    }

    /// <summary>Accept the checked rows, unless the validator refuses them: then <see cref="Problem"/> says why.</summary>
    public bool Accept()
    {
        Problem = _validate(Checked);
        return Problem is null;
    }

    void Refilter()
    {
        // Keep the highlighted row highlighted when it survives the filter change, as ProjectPicker does.
        int? held = _view.Count > 0 ? _view[Math.Min(Cursor, _view.Count - 1)] : null;
        _view = [.. Enumerable.Range(0, Items.Count).Where(i => Filter.Length == 0
            || Items[i].Name.Contains(Filter, StringComparison.OrdinalIgnoreCase))];
        Cursor = held is { } h ? Math.Max(0, _view.IndexOf(h)) : 0;
    }

    /// <summary>
    /// Draw <paramref name="select"/> inline under <paramref name="title"/> and <paramref name="subtitle"/> (markup)
    /// until enter or esc. Returns the checked rows, or null when the user cancelled. Throws when the terminal refuses
    /// live rendering; the caller falls back to printing.
    /// </summary>
    public static IReadOnlyList<int>? Show(MultiSelect select, string title, string subtitle, string pathLabel)
    {
        int top = 0;
        var body = new VStack { AutoFocus = true };

        // Markup's interpolated overload escapes its holes; a built string binds the parsing one (ProjectPicker.Show).
        void Line(string markup) => body.Children.Add(new Markup(markup));

        void Render()
        {
            var view = select.View;
            int window = Math.Min(Window, Math.Max(1, view.Count));
            if (select.Cursor < top)
            {
                top = select.Cursor;
            }
            if (select.Cursor >= top + window)
            {
                top = select.Cursor - window + 1;
            }
            top = Math.Max(0, Math.Min(top, Math.Max(0, view.Count - window)));

            var visible = view.Skip(top).Take(window).ToList();
            var width = ProjectPicker.TerminalWidth();
            var nameWidth = Math.Min(
                visible.Select(i => select.Items[i].Name.Length).DefaultIfEmpty(MinColumn).Max(),
                Math.Max(MinColumn, (width - MarkerWidth) / 2));
            var detailWidth = Math.Max(MinColumn, width - MarkerWidth - nameWidth - ColumnGap - 1);

            body.Children.Clear();
            Line($"[bold cyan]mutato[/] [dim]·[/] [bold]{title}[/]");
            Line($"  [dim]{subtitle}[/]");
            Line("");
            if (select.Filtering)
            {
                Line(
                    $"     [dim]filter[/] [bold]{AnsiMarkup.Escape(select.Filter)}[/][dim]▏  {view.Count} of {select.Items.Count}[/]");
            }

            for (int row = 0; row < visible.Count; row++)
            {
                var item = select.Items[visible[row]];
                var name = AnsiMarkup.Escape(ProjectPicker.Fit(item.Name, nameWidth));
                var detail = AnsiMarkup.Escape(TrimEnd(item.Detail, detailWidth));
                var box = select.IsChecked(visible[row]) ? "[green]◉[/]" : "[dim]○[/]";
                Line(top + row == select.Cursor
                    ? $"   [cyan]❯[/] {box} [bold cyan]{name}[/]  [dim]{detail}[/]"
                    : $"     {box} {name}  [dim]{detail}[/]");
            }

            if (view.Count == 0)
            {
                Line("     [dim]nothing matches — backspace to widen[/]");
            }

            Line("");
            Line($"     [dim]{select.Checked.Count} of {select.Items.Count} checked"
                + (view.Count > window ? $" · row {select.Cursor + 1} of {view.Count}" : "") + "[/]");
            if (view.Count > 0)
            {
                var room = width - 5 - pathLabel.Length - 1;
                Line(
                    $"     [dim]{pathLabel} [/]{AnsiMarkup.Escape(ProjectPicker.Shorten(select.Items[view[select.Cursor]].Path, room))}");
            }
            if (select.Problem is { } problem)
            {
                Line($"     [red]{AnsiMarkup.Escape(problem)}[/]");
            }
            Line("");
            Line(
                "  [dim]↑↓ move · space check · a all · n none · type to filter (/ first for a or n) · enter accept · esc cancel[/]");
        }

        Render();

        IReadOnlyList<int>? result = null;
        var done = false;
        body.KeyDown((_, e) =>
        {
            // Keys queued behind an enter or esc reach here before the loop sees done: the first decision stands.
            if (done)
            {
                e.Handled = true;
                return;
            }
            switch (e.Key)
            {
                case TerminalKey.Up:
                    select.Move(-1);
                    break;
                case TerminalKey.Down:
                    select.Move(1);
                    break;
                case TerminalKey.PageUp:
                    select.Move(-Window);
                    break;
                case TerminalKey.PageDown:
                    select.Move(Window);
                    break;
                case TerminalKey.Home:
                    select.Home();
                    break;
                case TerminalKey.End:
                    select.End();
                    break;
                case TerminalKey.Enter:
                    if (select.Accept())
                    {
                        result = select.Checked;
                        done = true;
                    }
                    break;
                case TerminalKey.Escape:
                    done = true;
                    break;
                case TerminalKey.Backspace:
                    select.Backspace();
                    break;
                case TerminalKey.Space:
                    select.Char(' ');
                    break;
                default:
                    // Raw mode (ISIG off): Ctrl-C arrives as a key, not a signal (ProjectPicker.Show).
                    if (e.Modifiers.HasFlag(TerminalModifiers.Ctrl) && e.Char is 'c' or Etx)
                    {
                        done = true;
                    }
                    else if (e.Char is Del)
                    {
                        select.Backspace();
                    }
                    else if (e.Char is { } c && c >= ' ')
                    {
                        select.Char(c);
                    }
                    break;
            }
            e.Handled = true;
            if (!done)
            {
                Render();
            }
        });

        var focused = false;
        Terminal.Live(
            body,
            ctx =>
            {
                // A live region focuses nothing by default: claim it on the first frame (ProjectPicker.Show).
                if (!focused)
                {
                    focused = true;
                    ctx.App.Focus(body);
                }
                return done ? TerminalLoopResult.Stop : TerminalLoopResult.Continue;
            },
            new TerminalLiveOptions { UpdateWaitDuration = TimeSpan.FromMilliseconds(33) });

        return result;
    }

    // The detail is a list read from its start ("→ Foo, Bar, …"), so it loses its tail, not its head.
    static string TrimEnd(string text, int width) =>
        width < 2 || text.Length <= width ? text : text[..(width - 1)] + "…";
}
