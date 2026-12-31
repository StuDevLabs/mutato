using System.Globalization;
using System.Text;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Records;

/// <summary>What a summary says the workflow could add to have the report linked from it. Only the token for the
/// pull request is suggested: the step that would let the report upload as an artifact of the run is more to ask, and
/// one tip is enough.</summary>
internal enum SummaryTip
{
    None,

    /// <summary>The workflow's token in mutato's step, to publish the reports to the pull request.</summary>
    PullRequest,
}

/// <summary>
/// The run's section of a GitHub Actions job summary, in GitHub-flavoured Markdown: the score as the console grades
/// it, the verdict counts, then the surviving mutants with links to their lines, the ignored ones with their reasons,
/// and a score per file, all folded.
/// GitHub refuses a step's summary over 1 MiB, so a section that would push the file past it drops its tables, then
/// everything but the headline. The same section is the summary published to a pull request's Artifacts tab.
/// </summary>
internal static class StepSummary
{
    public const long MaxBytes = 1024 * 1024;

    /// <summary>Where the summary's tip sends a reader whose workflow doesn't let the run publish to the pull request.
    /// </summary>
    public const string PullRequestDocsUrl = "https://mutato.dev/docs/ci/#the-reports-on-the-pull-request";

    private const int SurvivorRows = 100;
    private const int FewSurvivorRows = 20;
    private const int OpenSurvivors = 10;
    private const int FileRows = 200;
    private const int CodeChars = 80;

    private enum Detail
    {
        Full,
        Brief,
        Headline,
    }

    /// <summary>The bytes <paramref name="file"/> has left before GitHub's limit.</summary>
    public static long RoomIn(string file) => MaxBytes - (File.Exists(file) ? new FileInfo(file).Length : 0);

    /// <param name="room">The bytes the summary file has left before GitHub's limit.</param>
    /// <param name="reportUrl">The HTML report, linked from the heading.</param>
    /// <param name="tip">What, if anything, to say the workflow could add.</param>
    /// <param name="footer">A last line, kept at every level of detail.</param>
    /// <param name="pullRequestUrl">The report on the pull request's Artifacts tab, linked beside
    /// <paramref name="reportUrl"/>: the tab shows only to those who have turned its preview on.</param>
    /// <returns>The section, or null when not even its headline fits.</returns>
    public static string? Render(RunOutcome outcome, RunSummary summary, string target, Func<Mutant, string>? targetOf,
        GitHubActionsRun gh, string? reportUrl, SummaryTip tip, long room, string? footer = null,
        string? pullRequestUrl = null)
    {
        foreach (var detail in new[] { Detail.Full, Detail.Brief, Detail.Headline })
        {
            var text = Render(outcome, summary, target, targetOf, gh, reportUrl, pullRequestUrl, tip, footer, detail);
            if (Encoding.UTF8.GetByteCount(text) <= room)
            {
                return text;
            }
        }

        return null;
    }

    private static string Render(RunOutcome outcome, RunSummary s, string target, Func<Mutant, string>? targetOf,
        GitHubActionsRun gh, string? reportUrl, string? pullRequestUrl, SummaryTip tip, string? footer, Detail detail)
    {
        var md = new StringBuilder();
        var (color, verdict) = SummaryRenderer.ScoreStyle(s);
        var (score, measured) = SummaryRenderer.MeasuredScore(s);
        var scoreText = measured ? $"{Pct(score)}{(verdict.Length > 0 ? $" · {verdict}" : "")}" : verdict;
        var link = (reportUrl is null ? "" : $" · [View report]({reportUrl})")
            + (pullRequestUrl is null ? "" : $" · [On the pull request]({pullRequestUrl})");
        md.Append($"### {Dot(color)} Mutato: {Cell(scoreText)} — {Cell(target)}{link}")
            .AppendLine()
            .AppendLine();
        if (s.Diff is { } diff)
        {
            md.AppendLine(Scope(diff)).AppendLine();
        }

        var counts = new List<string>
        {
            $"**{N(s.Killed)}** killed{Timeouts(s)}",
            $"**{N(s.Survived)}** survived",
            $"**{N(s.NoCoverage)}** no coverage",
        };
        if (s.Unverified > 0)
        {
            counts.Add($"{N(s.Unverified)} unverified (not in the score)");
        }
        if (s.Unconfirmed > 0)
        {
            counts.Add($"{N(s.Unconfirmed)} unconfirmed kill{(s.Unconfirmed == 1 ? "" : "s")} (not in the score)");
        }
        if (outcome.Disabled.Count > 0)
        {
            counts.Add($"{N(outcome.Disabled.Count)} ignored (not in the score)");
        }
        md.Append($"**{N(outcome.Scored)}** mutants in **{Duration(s.TotalS)}**: {string.Join(" · ", counts)}")
            .AppendLine();
        if (s.Aborted)
        {
            md.AppendLine()
                .Append(
                    $"> [!WARNING]\n> The run was aborted: {N(outcome.Pending)} of {N(outcome.Scored)} mutants were never scored.")
                .AppendLine();
        }
        else if (outcome.Pending > 0)
        {
            md.AppendLine()
                .Append(
                    $"> [!WARNING]\n> {N(outcome.Pending)} of {N(outcome.Scored)} mutants were never scored, so the score leaves them out.")
                .AppendLine();
        }

        if (detail != Detail.Headline)
        {
            if (targetOf is not null)
            {
                AppendTargets(md, outcome, targetOf, scored: s.SystemicHardKills == 0);
            }
            AppendSurvivors(md, outcome, gh, detail == Detail.Full ? SurvivorRows : FewSurvivorRows, reportUrl);
            AppendIgnored(md, outcome, gh, detail == Detail.Full ? SurvivorRows : FewSurvivorRows, reportUrl);
            if (detail == Detail.Full)
            {
                AppendFiles(md, outcome, gh, scored: s.SystemicHardKills == 0);
            }
        }

        if (tip == SummaryTip.PullRequest)
        {
            md.AppendLine()
                .Append(
                    $"> [!TIP]\n> Give mutato's step the workflow's token to have the reports published to the pull request's Artifacts tab and linked here: [how]({PullRequestDocsUrl}).")
                .AppendLine();
        }

        if (footer is not null)
        {
            md.AppendLine().AppendLine(footer);
        }

        return md.AppendLine().ToString();
    }

    /// <summary>The section of a <c>--since</c> run with nothing to mutate: no score, since none was measured, and why.
    /// </summary>
    /// <returns>The section, or null when it doesn't fit.</returns>
    public static string? NothingToMutate(DiffScope diff, string target, string why, IReadOnlyList<Mutant> disabled,
        GitHubActionsRun gh, long room)
    {
        var headline = new StringBuilder()
            .AppendLine($"### {Dot("dim")} Mutato: nothing to mutate in the diff — {Cell(target)}")
            .AppendLine()
            .AppendLine(Scope(diff))
            .AppendLine()
            .AppendLine($"No mutant ran, so there is no score: {Cell(why)}.")
            .ToString();
        var full = new StringBuilder(headline);
        AppendIgnored(full, RunOutcome.Empty with { Disabled = disabled }, gh, SurvivorRows, reportUrl: null);
        return new[] { full.AppendLine().ToString(), headline + Environment.NewLine }
            .FirstOrDefault(text => Encoding.UTF8.GetByteCount(text) <= room);
    }

    /// <summary>What a <c>--since</c> run's score covers, under its heading.</summary>
    private static string Scope(DiffScope diff) =>
        $"**{DiffScope.Title}**, since <code>{Cell(diff.Since)}</code> (<code>{diff.ShortBase}</code>)";

    private static void AppendTargets(StringBuilder md, RunOutcome outcome, Func<Mutant, string> targetOf,
        bool scored)
    {
        md.AppendLine()
            .AppendLine("| Target | Score | Killed | Survived | No coverage |")
            .AppendLine("| --- | ---: | ---: | ---: | ---: |");
        foreach (var group in outcome.Catalog.GroupBy(targetOf).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var o = RunOutcome.From(group.ToList(), outcome.Verdicts, outcome.FirstTouchLeftWarm);
            md.Append(
                    $"| {Cell(group.Key)} | {Score(o.Killed, o.Survived, o.NoCoverage, scored)} | {N(o.Killed)} | {N(o.Survived)} | {N(o.NoCoverage)} |")
                .AppendLine();
        }
    }

    private static void AppendSurvivors(StringBuilder md, RunOutcome outcome, GitHubActionsRun gh, int rows,
        string? reportUrl)
    {
        var survivors = outcome.Survivors
            .OrderBy(m => m.Source?.File ?? m.DeclaringType, StringComparer.Ordinal)
            .ThenBy(m => m.Source?.StartLine ?? 0)
            .ThenBy(m => m.Id)
            .ToList();
        if (survivors.Count == 0)
        {
            return;
        }

        md.AppendLine()
            .AppendLine(survivors.Count <= OpenSurvivors ? "<details open>" : "<details>")
            .Append(
                $"<summary>{N(survivors.Count)} surviving mutant{(survivors.Count == 1 ? "" : "s")}: changes no test noticed</summary>")
            .AppendLine()
            .AppendLine()
            .AppendLine("| Where | Change | Operator |")
            .AppendLine("| --- | --- | --- |");
        foreach (var m in survivors.Take(rows))
        {
            md.Append($"| {Where(m, gh)} | {Change(m)} | {Cell(m.Operator)} |")
                .AppendLine();
        }
        if (survivors.Count > rows)
        {
            var report = reportUrl is null ? "the HTML report" : $"[the report]({reportUrl})";
            md.AppendLine()
                .Append($"…and {N(survivors.Count - rows)} more in {report}.")
                .AppendLine();
        }
        md.AppendLine()
            .AppendLine("</details>");
    }

    /// <summary>The mutants disable comments took out of the run, folded: a gated run shows what it left out of the
    /// score, and why.</summary>
    private static void AppendIgnored(StringBuilder md, RunOutcome outcome, GitHubActionsRun gh, int rows,
        string? reportUrl)
    {
        var ignored = outcome.Disabled
            .OrderBy(m => m.Source?.File ?? m.DeclaringType, StringComparer.Ordinal)
            .ThenBy(m => m.Source?.StartLine ?? 0)
            .ThenBy(m => m.Id)
            .ToList();
        if (ignored.Count == 0)
        {
            return;
        }

        md.AppendLine()
            .AppendLine("<details>")
            .Append(
                $"<summary>{N(ignored.Count)} ignored mutant{(ignored.Count == 1 ? "" : "s")}: taken out by disable comments</summary>")
            .AppendLine()
            .AppendLine()
            .AppendLine("| Where | Change | Reason |")
            .AppendLine("| --- | --- | --- |");
        foreach (var m in ignored.Take(rows))
        {
            md.Append($"| {Where(m, gh)} | {Change(m)} | {Cell(m.Disabled ?? "")} |")
                .AppendLine();
        }
        if (ignored.Count > rows)
        {
            var report = reportUrl is null ? "the HTML report" : $"[the report]({reportUrl})";
            md.AppendLine()
                .Append($"…and {N(ignored.Count - rows)} more in {report}.")
                .AppendLine();
        }
        md.AppendLine()
            .AppendLine("</details>");
    }

    private static void AppendFiles(StringBuilder md, RunOutcome outcome, GitHubActionsRun gh, bool scored)
    {
        var files = outcome.Catalog
            .Where(m => !m.IsData && m.Source is not null)
            .GroupBy(m => m.Source!.File)
            .Select(g =>
            {
                var o = RunOutcome.From(g.ToList(), outcome.Verdicts, outcome.FirstTouchLeftWarm);
                return (File: g.Key, o.Killed, o.Survived, o.NoCoverage);
            })
            .Where(f => f.Killed + f.Survived + f.NoCoverage > 0)
            .OrderBy(f => (double)f.Killed / (f.Killed + f.Survived + f.NoCoverage))
            .ThenBy(f => f.File, StringComparer.Ordinal)
            .ToList();
        if (files.Count == 0)
        {
            return;
        }

        md.AppendLine()
            .AppendLine("<details>")
            .AppendLine("<summary>Score by file, lowest first</summary>")
            .AppendLine()
            .AppendLine("| File | Score | Killed | Survived | No coverage |")
            .AppendLine("| --- | ---: | ---: | ---: | ---: |");
        foreach (var f in files.Take(FileRows))
        {
            md.Append(
                    $"| {Cell(Relative(f.File, gh))} | {Score(f.Killed, f.Survived, f.NoCoverage, scored)} | {N(f.Killed)} | {N(f.Survived)} | {N(f.NoCoverage)} |")
                .AppendLine();
        }
        if (files.Count > FileRows)
        {
            md.AppendLine()
                .Append($"…and {N(files.Count - FileRows)} more files.")
                .AppendLine();
        }
        md.AppendLine()
            .AppendLine("</details>");
    }

    private static string Where(Mutant m, GitHubActionsRun gh)
    {
        if (m.Source is not { } src)
        {
            return Cell(m.Location);
        }

        var text = Cell($"{Relative(src.File, gh)}:{src.StartLine}");
        return gh.SourceUrl(src.File, src.StartLine) is { } url ? $"[{text}]({url})" : text;
    }

    /// <summary>The mutated code as the rewriter replaced it, or the operator's symbol where the span runs over a line.
    /// </summary>
    private static string Change(Mutant m)
    {
        if (m.Source is { StartLine: var start, EndLine: var end } src && start == end && m.Replacement is { } after)
        {
            var before = src.SpanText.Trim();
            return after.Length == 0
                ? $"{Code(before)} removed"
                : $"{Code(before)} → {Code(after.Trim())}";
        }

        return Code(m.Symbol);
    }

    private static string Relative(string file, GitHubActionsRun gh)
    {
        if (gh.Workspace is not null)
        {
            return gh.RepoPath(file) ?? file;
        }

        var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), file);
        return relative.StartsWith("..", StringComparison.Ordinal) ? file : relative.Replace('\\', '/');
    }

    private static string Code(string text)
    {
        var flat = string.Join(' ', text.Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
        if (flat.Length > CodeChars)
        {
            flat = flat[..(CodeChars - 1)] + "…";
        }

        return $"<code>{Cell(flat)}</code>";
    }

    /// <summary>Text made safe for a Markdown table cell and link text: the characters HTML reads as markup, and the
    /// pipes, brackets and line breaks that would end the cell or the link, spelt as entities. Everything else, accented
    /// identifiers included, stays as it is.</summary>
    internal static string Cell(string text) => text
        .Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal)
        .Replace("|", "&#124;", StringComparison.Ordinal)
        .Replace("[", "&#91;", StringComparison.Ordinal)
        .Replace("]", "&#93;", StringComparison.Ordinal)
        .Replace("\r", "", StringComparison.Ordinal)
        .Replace("\n", " ", StringComparison.Ordinal);

    /// <summary>A row's score, or a dash where there is none: no mutants, or a run whose kills measure nothing
    /// (every warm run hard-killed with no test running).</summary>
    private static string Score(int killed, int survived, int noCoverage, bool scored)
    {
        var denom = killed + survived + noCoverage;
        return denom == 0 || !scored ? "—" : Pct(100.0 * killed / denom);
    }

    private static string Pct(double score) => score.ToString("F1", CultureInfo.InvariantCulture) + "%";

    private static string Timeouts(RunSummary s) =>
        s.Timeouts is > 0 and var n ? $" ({N(n)} by timeout)" : "";

    private static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>The console's grade colour as a coloured circle.</summary>
    private static string Dot(string color) => color switch
    {
        "green" => "🟢",
        "red" => "🔴",
        "dim" => "⚪",
        _ => "🟡",
    };

    internal static string Duration(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds)));
        return t.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours}h {t.Minutes}m")
            : t.TotalMinutes >= 1
                ? string.Create(CultureInfo.InvariantCulture, $"{t.Minutes}m {t.Seconds}s")
                : string.Create(CultureInfo.InvariantCulture, $"{t.Seconds}s");
    }
}
