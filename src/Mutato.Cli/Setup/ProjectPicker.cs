using Mutato.Cli.Infra;
using Mutato.Cli.Presentation;
using XenoAtom.Ansi;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;

namespace Mutato.Cli.Setup;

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
internal static class ProjectPicker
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
    /// is written to <paramref name="err"/> first). <paramref name="flags"/>: init's other options, appended to each
    /// printed command.
    /// </summary>
    public static Choice? Resolve(string root, string? project, string? testsProject, bool plain, TextWriter err,
        Func<ProjectDiscovery.Pair, bool>? hint = null, bool takeTop = false, string flags = "")
    {
        var analysis = ProjectDiscovery.Analyze(root);
        if (analysis.Error is { } error)
        {
            err.WriteLine(error);
            return null;
        }

        // A flag the user already passed is a constraint, not a suggestion: only offer pairs that
        // honour it. (Both flags set means Resolve was never called.)
        var pinnedProject = project is null ? null : Path.GetFullPath(project);
        var pinnedTests = testsProject is null ? null : Path.GetFullPath(testsProject);

        // As the platform compares paths: on Linux a pin on test/lib.tests names no other project than that one.
        bool Honours(ProjectDiscovery.Pair pair) =>
            (pinnedProject is null || PathCanon.Comparer.Equals(Path.GetFullPath(pair.Project), pinnedProject))
            && (pinnedTests is null || PathCanon.Comparer.Equals(Path.GetFullPath(pair.TestsProject), pinnedTests));

        if (analysis.Auto is { } auto)
        {
            if (Honours(auto))
            {
                return new Choice(auto, Prompted: false);
            }
            // The one pair discovery settles on disagrees with a flag: taking its other half would set up a test
            // project that can't test the project given, or the reverse.
            err.WriteLine(pinnedProject is not null
                ? $"no test project references {Path.GetFileName(pinnedProject)}, directly or through another project, "
                + "and discovery pairs no test project with it by name: pass --test-project for it"
                : $"{Path.GetFileName(pinnedTests)} references no other project, and discovery pairs no project with "
                + "it by name: pass --project for it");
            return null;
        }

        var candidates = analysis.Candidates.Where(c => Honours(c.Pair)).ToList();

        if (candidates.Count == 0)
        {
            // Nothing survived the pins — fall back to the flat listing, which shows everything.
            return ProjectDiscovery.Discover(root, err) is { } fallback
                ? new Choice(fallback, Prompted: false)
                : null;
        }

        // With nothing pinned, a hint never settles a pair whose suite references no project, as --yes never takes one:
        // a Stryker config naming the library doesn't make a package suite's build compile it.
        var unpinned = (pinnedProject ?? pinnedTests) is null;
        if (hint is not null
            && candidates.Where(c => hint(c.Pair) && !(unpinned && c.NoReference)).ToList() is { Count: > 0 } hinted)
        {
            if (hinted.Count == 1)
            {
                return new Choice(hinted[0].Pair, Prompted: false, Hinted: true);
            }
            candidates = hinted;
        }

        // A flag settles what only one pair honours, as the pair discovery settles on does: a suite named with
        // --test-project that takes its one target as a package.
        if ((pinnedProject ?? pinnedTests) is not null && candidates is [var only])
        {
            return new Choice(only.Pair, Prompted: false);
        }

        if (takeTop)
        {
            // With nothing pinned, never a pair whose suite references no project: its build compiles nothing to
            // mutate. Say so, rather than take one that fails after building.
            var top = unpinned
                ? candidates.FirstOrDefault(c => !c.NoReference)
                : candidates[0];
            if (top is null)
            {
                err.WriteLine(ProjectDiscovery.NoReferenceReason(candidates));
                return null;
            }
            return new Choice(top.Pair, Prompted: false, TookTop: top.Reason);
        }

        // RunUi.IsPlain is the repo-wide "is a human watching this terminal" rule; a prompt also
        // needs a keyboard on the other end, which redirected stdin (a script, a heredoc) is not.
        if (RunUi.IsPlain(plain) || Console.IsInputRedirected)
        {
            PrintShortlist(root, candidates, flags, err);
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
            PrintShortlist(root, candidates, flags, err);
            return null;
        }

        if (picked is { } pair)
        {
            return new Choice(pair, Prompted: true);
        }

        // Dismissing the picker was deliberate — don't answer it by dumping the same list as text.
        err.WriteLine("cancelled — nothing written. Re-run `mutato init` to pick, or pass --project/--test-project.");
        return null;
    }

    /// <summary>The choice as flags, so the picker teaches the CLI instead of hiding it.</summary>
    public static string CommandFor(string root, ProjectDiscovery.Pair pair) =>
        $"mutato init --project {Quote(Rel(root, pair.Project))} --test-project {Quote(Rel(root, pair.TestsProject))}";

    /// <summary>How init came by its targets and suites, for the flags line it echoes: settled by discovery alone,
    /// picked at the prompt, settled by a Stryker config's project / test-projects, or taken as the defaults by
    /// <c>--yes</c>.</summary>
    public enum How
    {
        Settled,
        Prompted,
        Hinted,
        TookDefaults
    }

    /// <summary>The targets and suites init sets up (ADR 0002), suites in sweep order. <see cref="Why"/>: the reason
    /// the top-ranked pair scored, when <c>--yes</c> took a pair from the pair shortlist. <see cref="Paired"/>: the pair
    /// discovery settles on its own, with no list or shortlist behind it (<see cref="ForRun"/>). <see cref="ShapedBy"/>:
    /// the Stryker config that made <see cref="ForRun"/>'s pick differ from what it would be without one.</summary>
    public sealed record Selection(
        IReadOnlyList<string> Targets,
        IReadOnlyList<string> Suites,
        How How,
        string? Why = null,
        bool Paired = false,
        string? ShapedBy = null);

    /// <summary>A Stryker config's say in the defaults: the project file it names, and its test-projects as full
    /// paths.</summary>
    public sealed record StrykerHint(string? Project, IReadOnlyList<string> Suites)
    {
        /// <summary>What the Stryker config at <paramref name="strykerConfig"/> says about the defaults: the project it
        /// names and its test-projects as full paths. Null for no config, a YAML one, or one that doesn't parse.</summary>
        internal static StrykerHint? From(string? strykerConfig)
        {
            if (strykerConfig is not { } rs || StrykerImport.IsYaml(rs)
                || StrykerImport.Parse(File.ReadAllText(rs), out _) is not { } options)
            {
                return null;
            }
            var named = StrykerImport.Map(options, "");
            var dir = Path.GetDirectoryName(rs)!;
            return new StrykerHint(
                named.ProjectName,
                [.. named.TestProjects.Select(t => Path.GetFullPath(Path.Combine(dir, t.Replace('\\', '/'))))]);
        }
    }

    /// <summary>
    /// Resolve the targets and suites to set up (ADR 0002): the targets first, then the suites that reach them, each a
    /// checklist with discovery's defaults checked (<see cref="ProjectDiscovery.Lists"/>). <paramref name="projects"/>
    /// / <paramref name="suites"/> are the flags the user passed: each skips its list. A list with one entry, one
    /// <paramref name="hint"/> settles, or defaults that are the pair discovery settles on its own ask nothing.
    /// <paramref name="yes"/> takes the defaults; without a terminal they are printed as a command to paste (with
    /// <paramref name="flags"/>, init's other options, appended) and the suite → target table, and null comes back.
    /// Null too when the user cancelled or nothing could be resolved, with the reason written to <paramref name="err"/>.
    /// A repo where no test project references another project falls back to <see cref="Resolve"/>'s pairs.
    /// </summary>
    public static Selection? ResolveSets(string root, IReadOnlyList<string>? projects, IReadOnlyList<string>? suites,
        bool plain, TextWriter err, StrykerHint? hint = null, bool yes = false, string flags = "")
    {
        var givenTargets = projects?.Select(p => Path.GetFullPath(p, root)).Distinct(PathCanon.Comparer).ToList();
        var givenSuites = suites?.Select(p => Path.GetFullPath(p, root)).Distinct(PathCanon.Comparer).ToList();
        var lists = ProjectDiscovery.InitLists(root, givenSuites);

        // The pair shortlist, for one pair: it matches by name, where the lists go by references.
        Selection? FromPairs() =>
            Resolve(root, givenTargets?.SingleOrDefault(), givenSuites?.SingleOrDefault(), plain, err,
                PairHint(hint), yes, flags) is { } c
                ? new Selection([c.Pair.Project], [c.Pair.TestsProject],
                    c.Prompted
                        ? How.Prompted
                        : c.Hinted ? How.Hinted : c.TookTop is null ? How.Settled : How.TookDefaults,
                    c.TookTop)
                : null;

        var unreached = givenTargets?.Where(t => !lists.Targets.Contains(t, PathCanon.Comparer)).ToList() ?? [];
        var idle = givenSuites?.Where(s => !lists.Suites.Any(f => PathCanon.Comparer.Equals(f.Path, s))).ToList() ?? [];
        if (lists.Targets.Count == 0 || unreached.Count > 0 || idle.Count > 0)
        {
            // A suite that consumes its target as a package reaches nothing: the pair shortlist matches by name.
            if (givenTargets is not { Count: > 1 } && givenSuites is not { Count: > 1 })
            {
                return FromPairs();
            }
            err.WriteLine(idle.Count > 0
                ? $"{Names(idle)} {(idle.Count == 1 ? "references" : "reference")} no other project: a test project can't test a target it doesn't reach"
                : $"no test project {(givenSuites is null ? $"under {root}" : $"of {Names(givenSuites)}")} references {Names(unreached)}, "
                    + "directly or through another project: pass --test-project for it");
            return null;
        }

        // List 1: the targets.
        var targets0 = givenTargets ?? lists.DefaultTargets;
        var targetsSettled = givenTargets is not null || lists.Targets.Count == 1;
        var hinted = false;
        // A hinted target set is taken only when every test project named on the command line reaches one of it;
        // otherwise the defaults, which cover each of them, stay.
        if (givenTargets is null && hint?.Project is { } strykerProject
            && lists.Targets.Where(t => NameIs(strykerProject, t)).ToList() is { Count: > 0 } named
            && IdleSuite(lists, givenSuites, named) is null)
        {
            targets0 = named;
            hinted = !targetsSettled && named.Count == 1;
            targetsSettled |= hinted;
        }

        // List 2: the suites that reach them.
        IReadOnlyList<string> DefaultSuites(IReadOnlyList<string> targets) =>
            givenSuites ?? lists.DefaultSuites(targets, hint?.Suites);

        bool SuitesSettled(IReadOnlyList<string> targets, out bool byHint)
        {
            byHint = false;
            if (givenSuites is not null || lists.SuitesFor(targets).Count == 1)
            {
                return true;
            }
            byHint = hint is { Suites: { Count: > 0 } wanted }
                && lists.SuitesFor(targets).Count(s => wanted.Contains(s.Path, PathCanon.Comparer)) == 1;
            return byHint;
        }

        var suites0 = DefaultSuites(targets0);
        var suitesSettled = SuitesSettled(targets0, out var suitesHinted);
        var settled = targetsSettled && suitesSettled;
        hinted |= settled && suitesHinted;
        var unpinned1x1 = givenTargets is null && givenSuites is null && !hinted && lists.Targets.Count == 1
            && lists.SuitesFor(targets0).Count == 1;
        var agrees = (!settled || unpinned1x1) && targets0 is [var onlyTarget] && suites0 is [var onlySuite]
            && ProjectDiscovery.Analyze(root).Auto is { } auto
            && SamePath(auto.Project, onlyTarget) && SamePath(auto.TestsProject, onlySuite);
        // One target and one suite by reference alone, with nothing pinning them, is not the whole story when
        // discovery doesn't pair them: a suite that takes the target as a package is offered by name, which only the
        // pair shortlist can do.
        if (unpinned1x1 && !agrees)
        {
            return FromPairs();
        }
        // The pair discovery settles on its own, with nothing more to offer by default, still asks nothing.
        settled |= agrees;

        if (settled)
        {
            return new Selection(targets0, suites0, hinted ? How.Hinted : How.Settled);
        }
        if (yes)
        {
            return new Selection(targets0, suites0, How.TookDefaults);
        }
        if (RunUi.IsPlain(plain) || Console.IsInputRedirected)
        {
            PrintDefaults(root, lists, givenTargets ?? lists.Targets, targets0, suites0, flags, err);
            return null;
        }

        IReadOnlyList<string>? chosenTargets, chosenSuites = null;
        try
        {
            chosenTargets = targetsSettled ? targets0 : AskTargets(root, lists, targets0, givenSuites);
            if (chosenTargets is not null)
            {
                chosenSuites = SuitesSettled(chosenTargets, out _)
                    ? DefaultSuites(chosenTargets)
                    : AskSuites(root, lists, chosenTargets, DefaultSuites(chosenTargets));
            }
        }
        catch
        {
            // The terminal refused live rendering: the printed defaults are a complete answer (as Resolve does).
            PrintDefaults(root, lists, givenTargets ?? lists.Targets, targets0, suites0, flags, err);
            return null;
        }

        if (chosenTargets is null || chosenSuites is null)
        {
            err.WriteLine(
                "cancelled — nothing written. Re-run `mutato init` to pick, or pass --project/--test-project.");
            return null;
        }
        return new Selection(chosenTargets, chosenSuites, How.Prompted);
    }

    /// <summary>
    /// What a run with no <c>--project</c>, <c>--test-project</c> or config sets up: the pair discovery
    /// settles on its own, else what <c>mutato init --yes</c> would write, a Stryker config beside the repo shaping it
    /// as it shapes init's. Never asks. Null, with discovery's reason or its candidates written to
    /// <paramref name="err"/>, when there's nothing init could set up either.
    /// </summary>
    public static Selection? ForRun(string root, TextWriter err)
    {
        var analysis = ProjectDiscovery.Analyze(root);
        if (analysis.Error is { } error)
        {
            err.WriteLine(error);
            return null;
        }
        if (analysis.Auto is { } pair)
        {
            return new Selection([pair.Project], [pair.TestsProject], How.Settled, Paired: true);
        }
        // Init's own answer under --yes: it prompts for nothing and, when it settles nothing, says so only in what it
        // writes to err, which the candidates below replace.
        var stryker = StrykerImport.Find(root);
        var hint = StrykerHint.From(stryker);
        if (ResolveSets(root, null, null, plain: true, TextWriter.Null, hint, yes: true) is { } defaults)
        {
            // The config gets the credit only where it changed the pick: under --yes it can shape the defaults
            // without settling them, and a hint nothing satisfies changes nothing.
            var without = hint is null
                ? defaults
                : ResolveSets(root, null, null, plain: true, TextWriter.Null, yes: true);

            bool Same(IReadOnlyList<string> a, IReadOnlyList<string> b) => a.SequenceEqual(b, PathCanon.Comparer);

            return without is not null && Same(without.Targets, defaults.Targets) && Same(
                without.Suites,
                defaults.Suites)
                ? defaults
                : defaults with { ShapedBy = Path.GetRelativePath(root, stryker!) };
        }
        // No suite reaches a project, so each likely takes what it tests as a package: say that, not the candidates a run
        // can't build.
        if (ProjectDiscovery.NoReferenceReason(analysis) is { } noReference)
        {
            err.WriteLine(noReference);
            return null;
        }
        ProjectDiscovery.Discover(root, err);
        return null;
    }

    /// <summary>For a run that took <see cref="ForRun"/>'s defaults rather than a pair discovery settles alone: one
    /// note line saying so and the init command that writes them to the config. Null for a settled pair.</summary>
    public static string? PinNote(string root, Selection picked)
    {
        if (picked.Paired)
        {
            return null;
        }
        var how = picked.ShapedBy is { } stryker
            ? $", as {stryker}'s project/test-projects pick it"
            : picked.How == How.TookDefaults && picked.Why is { } why
                ? $" (its top suggestion: {why})"
                : "";
        return $"  discovery : no one project/test pair stands out, so this run takes what `mutato init --yes` sets up{how}. "
            + $"To pin it, or choose again: {CommandFor(root, picked.Targets, picked.Suites)}";
    }

    /// <summary>The choice as flags: one <c>--project</c> per target, one <c>--test-project</c> per suite, then
    /// <paramref name="flags"/>.</summary>
    public static string CommandFor(
        string root,
        IEnumerable<string> targets,
        IEnumerable<string> suites,
        string flags = "") =>
        "mutato init"
        + string.Concat(targets.Select(t => $" --project {Quote(Rel(root, t))}"))
        + string.Concat(suites.Select(s => $" --test-project {Quote(Rel(root, s))}"))
        + flags;

    // List 1 on a terminal: every target a suite reaches, each with the suites that reach it.
    static IReadOnlyList<string>? AskTargets(string root, ProjectDiscovery.Lists lists, IReadOnlyList<string> defaults,
        IReadOnlyList<string>? givenSuites)
    {
        var items = lists.Targets.Select(t => new MultiSelect.Item(
                Name(t),
                "← " + string.Join(
                    ", ",
                    lists.Suites.Where(s => s.Reaches.Contains(t, PathCanon.Comparer)).Select(s => Name(s.Path))),
                Rel(root, t)))
            .ToList();
        var select = new MultiSelect(items, Indexes(lists.Targets, defaults), chosen =>
        {
            if (chosen.Count == 0)
            {
                return "check at least one project to mutate";
            }
            return IdleSuite(lists, givenSuites, [.. chosen.Select(i => lists.Targets[i])]) is { } idle
                ? $"{Name(idle)} (--test-project) reaches none of the checked projects"
                : null;
        });
        return MultiSelect.Show(select,
            "which projects should I mutate?",
            $"{lists.Targets.Count} projects that a test project references — checked: the suggestions",
            "mutate") is { } checkedRows
            ? [.. checkedRows.Select(i => lists.Targets[i])]
            : null;
    }

    // List 2 on a terminal: the suites that reach the chosen targets, each with which of them it reaches.
    static IReadOnlyList<string>? AskSuites(string root, ProjectDiscovery.Lists lists, IReadOnlyList<string> targets,
        IReadOnlyList<string> defaults)
    {
        var chosen = targets.ToHashSet(PathCanon.Comparer);
        var offered = lists.SuitesFor(targets);
        var items = offered.Select(s => new MultiSelect.Item(
                Name(s.Path),
                "→ " + string.Join(", ", s.Reaches.Where(chosen.Contains).Select(Name))
                + (s.Named.Any(chosen.Contains) || s.Direct.Any(chosen.Contains) ? "" : "  (through another project)"),
                Rel(root, s.Path)))
            .ToList();
        var select = new MultiSelect(items, Indexes(offered.Select(s => s.Path).ToList(), defaults), picked =>
        {
            if (picked.Count == 0)
            {
                return "check at least one test project";
            }
            var reached = picked.SelectMany(i => offered[i].Reaches).ToHashSet(PathCanon.Comparer);
            return targets.FirstOrDefault(t => !reached.Contains(t)) is { } missed
                ? $"no checked test project reaches {Name(missed)}"
                : null;
        });
        return MultiSelect.Show(select,
            "which test projects should run?",
            $"{offered.Count} reach {(targets.Count == 1 ? AnsiMarkup.Escape(Name(targets[0])) : $"the {targets.Count} projects")} — checked: those named for or referencing one",
            "tests ") is { } checkedRows
            ? ProjectDiscovery.Lists.InSweepOrder(targets, checkedRows.Select(i => offered[i].Path))
            : null;
    }

    // A test project named on the command line that reaches none of <paramref name="targets"/>, which the run refuses.
    static string? IdleSuite(ProjectDiscovery.Lists lists, IReadOnlyList<string>? givenSuites,
        IReadOnlyList<string> targets)
    {
        var picked = targets.ToHashSet(PathCanon.Comparer);
        return givenSuites?.FirstOrDefault(s => !lists.Suites.Single(f => PathCanon.Comparer.Equals(f.Path, s))
            .Reaches.Any(picked.Contains));
    }

    static IEnumerable<int> Indexes(IReadOnlyList<string> all, IReadOnlyList<string> wanted) =>
        Enumerable.Range(0, all.Count).Where(i => wanted.Contains(all[i], PathCanon.Comparer));

    // No keyboard: the defaults as one command to paste, and the tables to edit it from.
    static void PrintDefaults(string root, ProjectDiscovery.Lists lists, IReadOnlyList<string> universe,
        IReadOnlyList<string> targets, IReadOnlyList<string> suites, string flags, TextWriter err)
    {
        var inRun = targets.ToHashSet(PathCanon.Comparer);
        var shown = universe.ToHashSet(PathCanon.Comparer);
        var rows = lists.SuitesFor(universe);
        var checkedSuites = suites.ToHashSet(PathCanon.Comparer);

        err.WriteLine("could not settle which projects to mutate and which tests to run with. The suggestion, as a "
            + (OperatingSystem.IsWindows() ? "PowerShell command" : "command") + ":");
        err.WriteLine();
        err.WriteLine($"  {CommandFor(root, targets, suites, flags)}");
        err.WriteLine();
        err.WriteLine("Add or drop a --project / --test-project to change it (* = in the command above):");
        err.WriteLine();
        var width = universe.Select(t => Rel(root, t).Length).Concat(rows.Select(s => Rel(root, s.Path).Length)).Max();
        err.WriteLine($"    {"project".PadRight(width)}  tested by");
        foreach (var t in universe)
        {
            var by = rows.Where(s => s.Reaches.Contains(t, PathCanon.Comparer))
                .Select(s => Name(s.Path) + (checkedSuites.Contains(s.Path) ? "*" : ""));
            err.WriteLine(
                $"  {(inRun.Contains(t) ? "*" : " ")} {Rel(root, t).PadRight(width)}  {string.Join(", ", by)}");
        }
        err.WriteLine();
        err.WriteLine($"    {"test project".PadRight(width)}  reaches");
        foreach (var s in rows)
        {
            var reaches = s.Reaches.Where(shown.Contains).Select(t => Name(t) + (inRun.Contains(t) ? "*" : ""));
            err.WriteLine(
                $"  {(checkedSuites.Contains(s.Path) ? "*" : " ")} {Rel(root, s.Path).PadRight(width)}  {string.Join(", ", reaches)}");
        }
        err.WriteLine();
        err.WriteLine(
            "(run `mutato init` on a terminal to pick from these lists, or pass --yes to take the suggestion)");
    }

    // A Stryker hint as the pair shortlist reads it: a pair agrees with the project and test-projects it names.
    static Func<ProjectDiscovery.Pair, bool>? PairHint(StrykerHint? hint) =>
        hint is null || (hint.Project is null && hint.Suites.Count == 0)
            ? null
            : pair => (hint.Project is null || NameIs(hint.Project, pair.Project))
                && (hint.Suites.Count == 0 || hint.Suites.Any(s => SamePath(s, pair.TestsProject)));

    // A Stryker project is a file name ("Foo.csproj"), or a path whose file name is the project's.
    static bool NameIs(string strykerProject, string project) => string.Equals(
        Path.GetFileName(strykerProject.Replace('\\', '/')), Path.GetFileName(project), StringComparison.OrdinalIgnoreCase);

    static string Names(IEnumerable<string> paths) => string.Join(", ", paths.Select(Path.GetFileName));

    // No keyboard to prompt with: print the same ranked shortlist as copy-paste command lines.
    static void PrintShortlist(string root, IReadOnlyList<ProjectDiscovery.Candidate> candidates, string flags,
        TextWriter err)
    {
        err.WriteLine("could not auto-select a project/test pair. Most likely, best first"
            + (OperatingSystem.IsWindows() ? " (PowerShell commands)" : "") + ":");
        err.WriteLine();
        foreach (var c in candidates.Take(Window))
        {
            err.WriteLine($"  {CommandFor(root, c.Pair)}{flags}");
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
            // snap when a much longer name scrolls into view, rather than padding every row for a
            // name far down the list. See Columns.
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
            // relative paths of the highlighted row are what actually lands in .mutato/config.json.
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
            // Keys queued behind an enter or esc reach here before the loop sees done: the first decision stands.
            if (done)
            {
                e.Handled = true;
                return;
            }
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
    /// than to the whole candidate list: sizing to the list pads every visible row with dead space
    /// for names a hundred places further down. A gap you can see the cause of is fine; one you
    /// can't isn't.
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
    /// the tail — "…Messaging.Gateway.Rmq.Async" still identifies a project where
    /// "Acme.Messaging.Gate…" identifies nothing. The highlighted row's full paths are
    /// spelled out under the list either way.</summary>
    internal static string Fit(string name, int width) =>
        name.Length <= width ? name.PadRight(width) : Shorten(name, width);

    /// <summary>As <see cref="Fit"/>, but without padding — for text that isn't in a column.</summary>
    internal static string Shorten(string text, int width) =>
        width < 2 || text.Length <= width ? text : "…" + text[^(width - 1)..];

    internal static int TerminalWidth()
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

    /// <summary><paramref name="path"/> as one literal argument in a command printed to paste: as it is when it holds
    /// nothing a shell reads, else single-quoted, so a project named <c>$(…)</c> or with a backtick runs nothing. For a
    /// POSIX shell a <c>'</c> inside is written <c>'\''</c>; on Windows the quoting is PowerShell's, the default shell
    /// there, whose single quotes expand nothing (every single-quote delimiter inside doubled, the typographic ones
    /// too), where its double quotes would still run <c>$(…)</c>.</summary>
    // On Windows the commands are quoted for PowerShell, and the line before them says so: cmd.exe takes no single quote
    // for quoting.
    internal static string Quote(string path) => Quote(path, OperatingSystem.IsWindows());

    internal static string Quote(string path, bool windows) =>
        path.Length > 0 && path.All(
            c => char.IsAsciiLetterOrDigit(c) || (windows ? @"_.-\/:" : "_.-/:@%+=,").Contains(c))
            ? path
            : windows
                ? $"'{PowerShellLiteral(path)}'"
                : $"'{path.Replace("'", @"'\''")}'";

    // Inside PowerShell single quotes every single-quote delimiter is written twice: ASCII ' and the typographic ones,
    // U+2018 to U+201B, which PowerShell's tokenizer also takes for quotes.
    static string PowerShellLiteral(string path)
    {
        var literal = new System.Text.StringBuilder(path.Length + 2);
        foreach (var c in path)
        {
            literal.Append(c);
            if (c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B')
            {
                literal.Append(c);
            }
        }
        return literal.ToString();
    }
}
