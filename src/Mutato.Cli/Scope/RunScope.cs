using Mutato.Cli.Build;
using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Records;
using Mutato.Cli.Setup;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Scope;

/// <summary>The mutants a run's scope leaves in once its build is done, and a scope that leaves none, which ends the
/// run before the baseline.</summary>
internal static class RunScope
{
    /// <summary>The mutants of <paramref name="catalog"/> the run's scope leaves in. <paramref name="stop"/> is the
    /// exit code the run ends with, after saying why, when it leaves none; null when it goes on, which under
    /// --baseline-only it does with none left, so a caller goes by <paramref name="stop"/>, not the count.
    /// <paramref name="disabled"/> are the in-scope mutants a disable comment took out: never run, only reported.</summary>
    public static IReadOnlyList<Mutant> Narrow(RunPlan plan, IReadOnlyList<Mutant> catalog,
        IReadOnlyList<BuildOutput> builds, out int? stop, out IReadOnlyList<Mutant> disabled)
    {
        stop = null;
        disabled = [];
        var selectorsChecked = CheckSelectors(plan, builds);
        RunReporter.Current?.SelectorsChecked(plan.Files);
        var built = catalog.Count;
        if (TypeFilter.Split(plan.Filter) is { Length: > 0 } entries)
        {
            var named = catalog.Where(Named(entries, catalog, builds)).ToList();
            if (named.Count < catalog.Count)
            {
                SetupLog.Line(
                    $"  --filter {plan.Filter}: {named.Count} of {catalog.Count} mutants in the members named");
                catalog = named;
                if (catalog.Count == 0 && !plan.BaselineOnly)
                {
                    // Once the guard has seen each entry name code, what it names has nothing to mutate; unchecked,
                    // an entry may name nothing at all.
                    stop = NothingToMutate(plan,
                        selectorsChecked ? $"{plan.Filter} matched, but has no mutants"
                            : $"no mutants in the code {plan.Filter} names",
                        []);
                    return [];
                }
            }
        }
        var files = FileSelector.Split(plan.Files);
        if (files.Any(f => f.HasRange))
        {
            catalog = catalog.Where(m => m.Source is null
                || FileSelector.InScope(files, m.Source.File, m.Source.StartLine, m.Source.EndLine)).ToList();
            SetupLog.Line($"  --files {plan.Files}: {catalog.Count} of {built} mutants on the lines named");
        }
        // --since line filter: csc-mutato already skipped unchanged FILES (via
        // MUTATO_SINCE_FILES; fsc-mutato doesn't read it and instruments the whole
        // project — this filter is what keeps --since CORRECT there, at the cost of
        // wasted instrumentation). Drop mutants whose span misses the changed LINE
        // ranges. Before the warm/cold partition and coverage, so every downstream
        // phase — reroutes, sweep, report — sees only in-scope mutants.
        if (plan.SinceScope is { } sinceScope)
        {
            var total = catalog.Count;
            catalog = catalog.Where(m => m.Source is null
                || sinceScope.IntersectsChangedLines(m.Source.File, m.Source.StartLine, m.Source.EndLine)).ToList();
            SetupLog.Fact(SetupFact.Scope,
                $"  --since {plan.Since}: {catalog.Count} of {total} mutants intersect the changed lines",
                $"{catalog.Count:N0} of {total:N0} mutants intersect lines changed since {RunCards.Esc(plan.Since!)}");
            if (catalog.All(m => m.Disabled is not null) && !plan.BaselineOnly)
            {
                disabled = catalog;
                // What the build left out explains an empty run only when the build itself had nothing; mutants the
                // changed lines miss are not its doing.
                // Once the selectors are seen to name code (CheckSelectors), it is the change that left none of it.
                var named = (plan.Filter, plan.Files) switch
                {
                    _ when !selectorsChecked => "",
                    (null, null) => "",
                    ({ } f, null) => $"{f} matched, but has ",
                    (null, { } g) => $"{g} matched, but has ",
                    ({ } f, { } g) => $"{f} in {g} matched, but has ",
                };
                stop = SinceNothingToMutate(plan,
                    catalog.Count == 0 ? $"{named}no mutants in the changed lines"
                        : $"{named}only mutants disabled by comments in the changed lines",
                    GeneratedInScope(GeneratedSkips(builds), plan.Files, plan.ExcludeFiles, sinceScope.ChangedFiles),
                    built == 0 ? Excluded(builds) : null, disabled);
                return [];
            }
        }
        // A mutant a disable comment took out has no arm to run: it goes to the reports alone, as Ignored.
        disabled = [.. catalog.Where(m => m.Disabled is not null)];
        if (disabled.Count > 0)
        {
            catalog = [.. catalog.Where(m => m.Disabled is null)];
        }
        // A build that left nothing to mutate stops here, before the baseline. --baseline-only still runs: its point is
        // the suite green-check, not the mutants.
        if (catalog.Count == 0 && !plan.BaselineOnly)
        {
            stop = NothingToMutate(plan,
                NothingToMutateWhy(GeneratedInScope(GeneratedSkips(builds), plan.Files, plan.ExcludeFiles, null),
                    plan.ScopeLabel(),
                    built == 0 ? Excluded(builds) : null),
                disabled);
        }
        return catalog;
    }

    /// <summary>Is a mutant in code a <c>--filter</c> entry names? The front-ends compiled in every type an entry
    /// reaches, so of the entries that reach the mutant's type, one has to name the type, or the member that owns the
    /// mutant. A mutant no entry reaches was the front-end's to keep, and stays. A member entry's type is the longest
    /// one the code declares that it starts with.</summary>
    private static Func<Mutant, bool> Named(string[] entries, IReadOnlyList<Mutant> catalog,
        IReadOnlyList<BuildOutput> builds)
    {
        var types = new HashSet<string>(
            catalog.Select(m => m.DeclaringType)
                .Concat(builds.SelectMany(b => b.Parts).SelectMany(p => p.Declared?.Types ?? []))
                .Select(TypeFilter.Normalize),
            StringComparer.OrdinalIgnoreCase);
        var selectors = entries
            .Select(e => (Entry: e, Reaches: TypeFilter.For(e), Member: MemberSelector.For(e, types.Contains)))
            .ToList();
        return m =>
        {
            var reaching = selectors.Where(s => s.Reaches(m.DeclaringType)).ToList();
            return reaching.Count == 0
                || reaching.Any(s => TypeFilter.Selects(s.Entry, m.DeclaringType) || s.Member(m.Owner));
        };
    }

    /// <summary>Stops the run, before the baseline, when a selector names nothing in the code its targets declare
    /// (<see cref="SelectorGuard"/>). A target whose compile left no record of what it declares can't be checked
    /// against, and a selector may name its code, so then nothing is checked. True when every selector was checked
    /// and named code.</summary>
    private static bool CheckSelectors(RunPlan plan, IReadOnlyList<BuildOutput> builds)
    {
        if (plan.Filter is null && plan.Files is null)
        {
            return true;
        }
        var targets = builds.SelectMany(b => b.Parts)
            .GroupBy(p => p.Project, PathCanon.Comparer)
            .Select(g => (Project: g.Key, Declared: g.Select(p => p.Declared).FirstOrDefault(d => d is not null)))
            .ToList();
        if (targets.Any(t => t.Declared is null))
        {
            return false;
        }
        var origin = new SelectorGuard.Origin(
            plan.Config.Filter is { } configFilter && plan.Filter == configFilter,
            plan.Config.Files is { Length: > 0 } configFiles && plan.Files == string.Join(',', configFiles));
        var misses = SelectorGuard.Misses(plan.Filter, plan.Files,
            [
                .. targets.Select(
                    t => new SelectorGuard.Declared(Path.GetFileNameWithoutExtension(t.Project), t.Declared!))
            ],
            origin);
        if (misses.Count == 0)
        {
            // A filter is checked only against targets that recorded their types and members.
            return plan.Filter is null || targets.All(t => t.Declared is { Types: not null, Members: not null });
        }
        RunReporter.Current?.SelectorMiss(string.Join(" ", misses));
        throw ExitException.Refused(misses.Select(m => $"mutato: {m}")
            .Append("  A selector that names nothing stops the run, so it can't pass for code that was checked."));
    }

    /// <summary>--since found nothing to run: report the empty scope as a pass (exit 0).
    /// An empty Stryker JSON is still written when asked for, so CI report parsers see a
    /// well-formed artifact; the HTML report only when disabled mutants are left to list — else this message is the
    /// artifact. <paramref name="excluded"/> is
    /// what the build left out on purpose, from <see cref="InstrumentationRecovery.ExcludedSaid"/>; <paramref
    /// name="disabled"/> the mutants left in scope that a disable comment took out, which both reports still list.</summary>
    public static int SinceNothingToMutate(RunPlan plan, string why, int generated = 0, string? excluded = null,
        IReadOnlyList<Mutant>? disabled = null)
    {
        var baseSha = plan.SinceScope!.BaseSha;
        var mergeBase = baseSha[..Math.Min(12, baseSha.Length)];
        // Changed files skipped as generated are the one cause a flag undoes.
        var hint = generated > 0
            ? $"; {generated} changed file(s) were skipped as generated: pass --include-generated to mutate them"
            : "";
        var left = excluded is null ? "" : $": {excluded}";
        Out.Say(
            $"  --since {plan.Since}: {why} since merge-base {mergeBase}{left} — nothing to mutate in the diff{hint}.");
        // A detached run's status says so too, or `status` reads a bare "completed".
        RunReporter.Current?.NothingToMutate(
            $"{why} since {plan.Since}, merge-base {mergeBase}{left}{hint}",
            DiffScope.Of(plan));
        return WriteEmptyReport(plan, $"{why}{left}{hint}", disabled ?? []);
    }

    /// <summary>What each target's compile skipped as generated. A target an earlier suite built is read again by a
    /// later one, and a per-run sidecar only the first time, so each target's fullest record stands.</summary>
    private static List<GeneratedSkip> GeneratedSkips(IEnumerable<BuildOutput> builds) =>
        builds.SelectMany(b => b.Parts)
            .GroupBy(p => p.Project, PathCanon.Comparer)
            .Select(g => g.Select(p => p.Generated).MaxBy(s => s.Files.Count)!)
            .ToList();

    /// <summary>How many of the skipped generated files the run would otherwise have mutated: those
    /// <paramref name="files"/> (--files) matches and <paramref name="excludeFiles"/> (--exclude-files) doesn't, and,
    /// under --since, those in <paramref name="changed"/>. A generated file the run would leave out anyway is no reason
    /// it is empty, so it earns no --include-generated hint.</summary>
    internal static int GeneratedInScope(IReadOnlyList<GeneratedSkip> skipped, string? files, string? excludeFiles,
        IReadOnlyCollection<string>? changed)
    {
        var include = FileSelector.Split(files).Select(s => s.Glob).ToArray();
        var exclude = FileGlob.Split(excludeFiles);
        var changedSet = changed is null ? null : new HashSet<string>(changed, PathCanon.Comparer);
        return skipped.SelectMany(s => s.Files)
            .Distinct(PathCanon.Comparer)
            .Count(f => FileGlob.InScope(f, include, exclude) && (changedSet is null || changedSet.Contains(f)));
    }

    /// <summary>What every target's rewrite left out on purpose, said as one run's, invariants included; null when
    /// nothing was. A target an earlier suite built is read again by a later one, so each target counts once.</summary>
    private static string? Excluded(IEnumerable<BuildOutput> builds) =>
        InstrumentationRecovery.Combine(builds.SelectMany(b => b.Parts)
                .Where(p => p.Recovery is not null)
                .DistinctBy(p => p.Project, PathCanon.Comparer)
                .Select(p => p.Recovery)
                .ToList())?.ExcludedSaid(invariants: true);

    /// <summary>Why a build left no mutants: the generated files in scope it skipped, first when there are any, since
    /// that is the one a flag undoes; then what the code itself excluded (<paramref name="excluded"/>, from
    /// <see cref="InstrumentationRecovery.ExcludedSaid"/>); otherwise only the scope that held none.</summary>
    internal static string NothingToMutateWhy(int generated, string scope, string? excluded = null)
    {
        var why = generated > 0
            ? $"no mutants in {scope} after skipping {generated} generated file(s): pass --include-generated to mutate them"
            : $"no mutants in {scope}";
        return excluded is null ? why : $"{why}{(generated > 0 ? ";" : ":")} {excluded}";
    }

    /// <summary>A build that left no mutants: said, and the run ends completed with an empty report, as a --since run
    /// with nothing changed does. An empty scope passes unmeasured (<c>ExitCodes.IsBelowBreak</c>).</summary>
    private static int NothingToMutate(RunPlan plan, string why, IReadOnlyList<Mutant> disabled)
    {
        SetupLog.Urgent($"mutato: {why} — nothing to mutate, so the run stops before the baseline.");
        RunReporter.Current?.NothingToMutate(why, DiffScope.Of(plan));
        return WriteEmptyReport(plan, why, disabled);
    }

    // Nothing ran, so nothing scored: the SARIF log, when asked for, has no results, and the JSON is well-formed and
    // empty but for the mutants a disable comment took out. Those are the one thing a report says here, so the HTML report is written only for them.
    // A --since run also says so in the GitHub job summary, where its score would have been.
    private static int WriteEmptyReport(RunPlan plan, string why, IReadOnlyList<Mutant> disabled)
    {
        var diff = DiffScope.Of(plan);
        var outcome = RunOutcome.Empty with { Disabled = disabled };
        if (plan.Json is { } jf)
        {
            RunReport.WriteArtifact(jf,
                ReportSchema.BuildReport(outcome, high: plan.Config.Thresholds?.High, low: plan.ThresholdBreak,
                    diff: diff, nothingToMutate: diff is null ? null : why));
            Out.Say($"  Stryker JSON: {jf}");
        }

        if (plan.Sarif is { } sf)
        {
            RunReport.WriteArtifact(sf,
                SarifReport.Build(outcome, SarifReport.RootOf(Directory.GetCurrentDirectory()), diff: diff));
            Out.Say($"  SARIF: {sf}");
        }

        if (disabled.Count > 0 && !plan.NoHtml)
        {
            var hf = plan.Html ?? RunReporter.Current?.DefaultHtmlReport
                ?? MutatoDir.DefaultHtmlReportPath(Directory.GetCurrentDirectory());
            if (plan.Html is null)
            {
                MutatoDir.EnsureCreated(Directory.GetCurrentDirectory());
            }

            RunReport.WriteArtifact(hf, HtmlReport.Render(outcome, Path.GetFileName(plan.Project), plan.Time,
                noScore: "every mutant in scope is disabled by a comment, so none ran",
                high: plan.Config.Thresholds?.High, thresholdBreak: plan.ThresholdBreak, diff: diff,
                nothingToMutate: true));
            RunReporter.Current?.ReportWritten(hf);
            Out.Say($"  report: {hf}");
        }

        if (diff is not null)
        {
            RunReport.WriteGitHubNothingToMutate(GitHubActionsRun.Current(), diff,
                SuiteBuild.DisplayName([.. plan.Projects.Select(p => Path.GetFileName(p))]), why, disabled, Out.Say);
        }

        return 0;
    }
}
