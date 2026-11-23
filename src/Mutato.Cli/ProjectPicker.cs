using XenoAtom.Ansi;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Input;

namespace Mutato.Cli;

/// <summary>
/// `mutato init`'s answer to an ambiguous repo. When <see cref="ProjectDiscovery"/> can't commit to
/// one (target, tests) pair, this offers the ranked shortlist as an inline live list — arrow keys,
/// type-to-filter, enter — instead of printing two flat lists of paths and exiting 1.
/// <para>
/// Interactive only. Piped, in CI, with NO_COLOR, or with stdin redirected it falls back to a
/// printed shortlist where every line is a ready-to-paste command — the same information, in the
/// only form that's useful without a keyboard.
/// </para>
/// <para>
/// The widget is hand-rolled on a <c>Terminal.Live</c> region (the same primitive as
/// <see cref="LiveRunUi"/> and <see cref="BuildProgress"/>) rather than the library's
/// <c>SelectionPrompt</c>: that prompt is a dropdown whose popup needs a fullscreen app and throws
/// inline, and a custom <c>ItemTemplate</c> on the inline list controls renders nothing.
/// </para>
/// </summary>
public static class ProjectPicker
{
    // Rows visible at once. Beyond this the list scrolls and shows a position counter; the
    // filter is the real answer for big repos.
    const int Window = 10;

    // Column layout.
    const int MinColumn = 12;
    const int MarkerWidth = 5; // "   ❯ "
    const int ColumnGap = 2;
    const int DefaultTerminalWidth = 100;
    const string TargetHeader = "mutate";
    const string TestsHeader = "using tests";

    // Control bytes the live host delivers as characters rather than as named keys.
    const char Etx = '\u0003'; // Ctrl-C
    const char Del = '\u007f'; // backspace, on terminals that don't name it

    /// <summary>The resolved pair, and whether the user chose it at the prompt (as opposed to
    /// discovery settling it on its own) — the caller echoes the equivalent flags after a pick.
    /// <see cref="Hinted"/>: an ambiguous shortlist was settled by the caller's hint alone.
    /// <see cref="TookTop"/>: the reason the top-ranked pair scored, when <c>--yes</c> took it
    /// without asking.</summary>
    public sealed record Choice(ProjectDiscovery.Pair Pair, bool Prompted, bool Hinted = false, string? TookTop = null);

    /// <summary>
    /// Resolve the pair to set up, prompting when discovery is ambiguous. <paramref name="project"/>
    /// / <paramref name="testsProject"/> pin either side when the user already passed a flag — the
    /// shortlist is narrowed to pairs that agree with them. <paramref name="hint"/> (e.g. an existing
    /// Stryker config's project) only ever narrows an AMBIGUOUS shortlist — never an auto-selected
    /// pair or a flag — and is ignored when no candidate satisfies it. <paramref name="takeTop"/>
    /// (<c>--yes</c>) answers what's left with its top-ranked pair instead of a prompt or a printed
    /// shortlist. Returns null when there is nothing to choose from or the user cancelled (a reason
    /// is written to <paramref name="err"/> first).
    /// </summary>
    public static Choice? Resolve(string root, string? project, string? testsProject, bool plain, TextWriter err,
        Func<ProjectDiscovery.Pair, bool>? hint = null, bool takeTop = false)
    {
        var analysis = ProjectDiscovery.Analyze(root);
        if (analysis.Error is { } error)
        {
            err.WriteLine(error);
            return null;
        }
        if (analysis.Auto is { } auto)
        {
            return new Choice(auto, Prompted: false);
        }

        // A flag the user already passed is a constraint, not a suggestion: only offer pairs that
        // honour it. (Both flags set means Resolve was never called.)
        var pinnedProject = project is null ? null : Path.GetFullPath(project);
        var pinnedTests = testsProject is null ? null : Path.GetFullPath(testsProject);
        var candidates = analysis.Candidates
            .Where(c => pinnedProject is null || SamePath(c.Pair.Project, pinnedProject))
            .Where(c => pinnedTests is null || SamePath(c.Pair.TestsProject, pinnedTests))
            .ToList();

        if (candidates.Count == 0)
        {
            // Nothing survived the pins — fall back to the flat listing, which shows everything.
            return ProjectDiscovery.Discover(root, err) is { } fallback
                ? new Choice(fallback, Prompted: false)
                : null;
        }

        if (hint is not null && candidates.Where(c => hint(c.Pair)).ToList() is { Count: > 0 } hinted)
        {
            if (hinted.Count == 1)
            {
                return new Choice(hinted[0].Pair, Prompted: false, Hinted: true);
            }
            candidates = hinted;
        }

        if (takeTop)
        {
            return new Choice(candidates[0].Pair, Prompted: false, TookTop: candidates[0].Reason);
        }

        // RunUi.IsPlain is the repo-wide "is a human watching this terminal" rule; a prompt also
        // needs a keyboard on the other end, which redirected stdin (a script, a heredoc) is not.
        if (RunUi.IsPlain(plain) || Console.IsInputRedirected)
        {
            PrintShortlist(root, candidates, err);
            return null;
        }

        ProjectDiscovery.Pair? picked;
        try
        {
            picked = Show(root, candidates);
        }
        catch
        {
            // The terminal refused live rendering (odd PTY, size probe failure, …). The printed
            // shortlist is a complete answer, so degrade to it rather than fail with a stack trace.
            PrintShortlist(root, candidates, err);
            return null;
        }

        if (picked is { } pair)
        {
            return new Choice(pair, Prompted: true);
        }

        // Dismissing the picker was deliberate — don't answer it by dumping the same list as text.
        err.WriteLine("cancelled — nothing written. Re-run `mutato init` to pick, or pass --project/--tests-project.");
        return null;
    }

    /// <summary>The choice as flags, so the picker teaches the CLI instead of hiding it.</summary>
    public static string CommandFor(string root, ProjectDiscovery.Pair pair) =>
        $"mutato init --project {Quote(Rel(root, pair.Project))} --tests-project {Quote(Rel(root, pair.TestsProject))}";

    // No keyboard to prompt with: print the same ranked shortlist as copy-paste command lines.
    static void PrintShortlist(string root, IReadOnlyList<ProjectDiscovery.Candidate> candidates, TextWriter err)
    {
        err.WriteLine("could not auto-select a project/test pair. Most likely, best first:");
        err.WriteLine();
        foreach (var c in candidates.Take(Window))
        {
            err.WriteLine($"  {CommandFor(root, c.Pair)}");
            err.WriteLine($"      {c.Reason}");
        }
        if (candidates.Count > Window)
        {
            err.WriteLine($"  … and {candidates.Count - Window} more");
        }
        err.WriteLine();
        err.WriteLine("(run `mutato init` on a terminal to pick one interactively)");
    }

    // The inline picker. Returns the chosen pair, or null if the user pressed esc / Ctrl-C.
    static ProjectDiscovery.Pair? Show(string root, IReadOnlyList<ProjectDiscovery.Candidate> all)
    {
        var filter = "";
        var view = all.ToList();
        int selected = 0, top = 0;
        int targetWidth = 0, testsWidth = 0;

        var body = new VStack { AutoFocus = true };

        // Markup's interpolated-string overload ESCAPES its holes, so markup spliced in from a
        // variable would render as literal "[cyan]…[/]". Building the line first binds the plain
        // string overload, which parses it.
        void Line(string markup) => body.Children.Add(new Markup(markup));

        void Render()
        {
            int window = Math.Min(Window, Math.Max(1, view.Count));
            if (selected < top)
            {
                top = selected;
            }
            if (selected >= top + window)
            {
                top = selected - window + 1;
            }
            top = Math.Max(0, Math.Min(top, Math.Max(0, view.Count - window)));

            // Re-fit the columns to the rows about to be drawn. Doing this per frame means they
            // snap when a much longer name scrolls into view, which is the honest trade: the
            // alternative (size once, to all candidates) is what left a Brighter-sized list with
            // ~30 columns of dead space on every visible row. See Columns.
            (targetWidth, testsWidth) = Columns(view.Skip(top).Take(window));

            body.Children.Clear();
            Line("[bold cyan]mutato[/] [dim]·[/] [bold]which project should I mutate?[/]");
            Line($"  [dim]{all.Count} plausible pairs here — none stood out, so take your pick[/]");
            Line("");
            Line(filter.Length == 0
                ? $"     [dim]{TargetHeader.PadRight(targetWidth + ColumnGap)}{TestsHeader.PadRight(testsWidth)}[/]"
                : $"     [dim]filter[/] [bold]{AnsiMarkup.Escape(filter)}[/][dim]▏  {view.Count} of {all.Count}[/]");

            for (int row = 0; row < window && top + row < view.Count; row++)
            {
                int i = top + row;
                var c = view[i];
                // Fit first, escape second: escaping doubles a '[' that still renders as one cell,
                // so measuring the escaped form would over-count and break the column.
                var target = AnsiMarkup.Escape(Fit(Name(c.Pair.Project), targetWidth));
                var tests = AnsiMarkup.Escape(Fit(Name(c.Pair.TestsProject), testsWidth));
                Line(i == selected
                    ? $"   [cyan]❯[/] [bold cyan]{target}[/]  {tests}  [dim]{c.Reason}[/]"
                    : $"     [bold]{target}[/]  {tests}  [dim]{c.Reason}[/]");
            }

            if (view.Count == 0)
            {
                Line("     [dim]nothing matches — backspace to widen[/]");
            }
            else if (view.Count > window)
            {
                Line($"     [dim]{selected + 1} of {view.Count}[/]");
            }

            // The names above are ambiguous on their own in a repo with parallel trees; the full
            // relative paths of the highlighted row are what actually lands in mutation-config.json.
            // Shortened from the front like the columns — the terminal would otherwise clip the
            // tail, which is the half that names the project.
            Line("");
            if (view.Count > 0)
            {
                var room = TerminalWidth() - MarkerWidth - "mutate ".Length;
                Line($"     [dim]mutate [/]{AnsiMarkup.Escape(Shorten(Rel(root, view[selected].Pair.Project), room))}");
                Line(
                    $"     [dim]tests  [/]{AnsiMarkup.Escape(Shorten(Rel(root, view[selected].Pair.TestsProject), room))}");
                Line("");
            }
            Line("  [dim]↑↓ move · type to filter · enter select · esc cancel[/]");
        }

        void Refilter()
        {
            // Keep the highlighted pair highlighted across a filter change when it survives —
            // typing to narrow and backspacing to widen shouldn't lose your place.
            var held = view.Count > 0 ? view[Math.Min(selected, view.Count - 1)] : null;
            view = all.Where(Matches).ToList();
            selected = held is not null ? Math.Max(0, view.IndexOf(held)) : 0;
            Render();

            bool Matches(ProjectDiscovery.Candidate c) =>
                filter.Length == 0
                || Name(c.Pair.Project).Contains(filter, StringComparison.OrdinalIgnoreCase)
                || Name(c.Pair.TestsProject).Contains(filter, StringComparison.OrdinalIgnoreCase);
        }

        Render();

        ProjectDiscovery.Pair? result = null;
        var done = false;
        body.KeyDown((_, e) =>
        {
            switch (e.Key)
            {
                case TerminalKey.Up:
                    Move(-1);
                    break;
                case TerminalKey.Down:
                    Move(1);
                    break;
                case TerminalKey.PageUp:
                    Move(-Window);
                    break;
                case TerminalKey.PageDown:
                    Move(Window);
                    break;
                case TerminalKey.Home:
                    selected = 0;
                    Render();
                    break;
                case TerminalKey.End:
                    selected = Math.Max(0, view.Count - 1);
                    Render();
                    break;
                case TerminalKey.Enter:
                    if (view.Count > 0)
                    {
                        result = view[selected].Pair;
                        done = true;
                    }
                    break;
                case TerminalKey.Escape:
                    done = true;
                    break;
                case TerminalKey.Backspace:
                    Backspace();
                    break;
                default:
                    // The live host runs the terminal raw (ISIG off), so Ctrl-C arrives as a key
                    // event rather than a signal — without this the picker can't be quit.
                    if (e.Modifiers.HasFlag(TerminalModifiers.Ctrl) && e.Char is 'c' or Etx)
                    {
                        done = true;
                    }
                    else if (e.Char is Del)
                    {
                        // Some terminals report backspace as DEL rather than as the named key.
                        Backspace();
                    }
                    else if (e.Char >= ' ')
                    {
                        filter += e.Char;
                        Refilter();
                    }
                    break;
            }
            e.Handled = true;

            void Backspace()
            {
                if (filter.Length > 0)
                {
                    filter = filter[..^1];
                    Refilter();
                }
            }

            void Move(int delta)
            {
                if (view.Count == 0)
                {
                    return;
                }
                selected = Math.Abs(delta) == 1
                    ? (selected + delta + view.Count) % view.Count // wrap on single steps
                    : Math.Clamp(selected + delta, 0, view.Count - 1); // clamp on page jumps
                Render();
            }
        });

        var focused = false;
        Terminal.Live(
            body,
            ctx =>
            {
                // Key events only route to a focused visual, and a live region focuses nothing
                // by default — claim it on the first frame, once the app exists.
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

    /// <summary>
    /// Width of the two name columns, sized to the rows <paramref name="visible"/> on screen rather
    /// than to the whole candidate list. Brighter makes the case: 123 pairs whose names run 6→65
    /// characters, but the top-ranked screenful is nearly all "Paramore.Brighter" (17) — sizing to
    /// the list pads every visible row with ~30 columns of dead space to accommodate names a
    /// hundred places further down. A gap you can see the cause of is fine; one you can't isn't.
    /// <para>
    /// Then shrunk — widest column first — until the row fits the terminal, so a long name can
    /// never wrap a row onto two lines and wreck the layout. Whatever still doesn't fit is
    /// front-ellipsized by <see cref="Fit"/>.
    /// </para>
    /// </summary>
    static (int Target, int Tests) Columns(IEnumerable<ProjectDiscovery.Candidate> visible)
    {
        var rows = visible.ToList();
        var target = Math.Max(TargetHeader.Length, Widest(rows.Select(c => Name(c.Pair.Project))));
        var tests = Math.Max(TestsHeader.Length, Widest(rows.Select(c => Name(c.Pair.TestsProject))));

        // Everything that isn't a name column: the "   ❯ " marker, the two column gaps, and the
        // reason, which is last and drawn at its natural width.
        var chrome = MarkerWidth + (2 * ColumnGap) + Widest(rows.Select(c => c.Reason));
        var available = Math.Max(2 * MinColumn, TerminalWidth() - chrome);
        while (target + tests > available)
        {
            if (target >= tests && target > MinColumn)
            {
                target--;
            }
            else if (tests > MinColumn)
            {
                tests--;
            }
            else
            {
                break; // narrower than two minimum columns: let it be cramped rather than loop
            }
        }
        return (target, tests);

        static int Widest(IEnumerable<string> values) => values.Select(v => v.Length).DefaultIfEmpty(0).Max();
    }

    /// <summary>Pad or shorten <paramref name="name"/> to exactly <paramref name="width"/> cells.
    /// Shortening drops the FRONT: these are dotted .NET project names whose distinguishing part is
    /// the tail — "…Brighter.MessagingGateway.RMQ.Async" still identifies a project where
    /// "Paramore.Brighter.MessagingGate…" identifies nothing. The highlighted row's full paths are
    /// spelled out under the list either way.</summary>
    static string Fit(string name, int width) =>
        name.Length <= width ? name.PadRight(width) : Shorten(name, width);

    /// <summary>As <see cref="Fit"/>, but without padding — for text that isn't in a column.</summary>
    static string Shorten(string text, int width) =>
        width < 2 || text.Length <= width ? text : "…" + text[^(width - 1)..];

    static int TerminalWidth()
    {
        try
        {
            var width = Console.WindowWidth;
            return width > 0 ? width : DefaultTerminalWidth;
        }
        catch
        {
            // No console attached to measure (redirected, odd host): assume a conventional width.
            return DefaultTerminalWidth;
        }
    }

    static string Name(string csproj) => Path.GetFileNameWithoutExtension(csproj);

    static string Rel(string root, string path) => Path.GetRelativePath(root, path);

    static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    static string Quote(string path) => path.Contains(' ') ? $"\"{path}\"" : path;
}
