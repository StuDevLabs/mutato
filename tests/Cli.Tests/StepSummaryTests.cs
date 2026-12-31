using System.Text;
using Mutato.Cli;
using static Cli.Tests.ExitCodeTests;

namespace Cli.Tests;

/// <summary>
/// The run's section of a GitHub Actions job summary: the score graded as the console grades it, the counts, the
/// survivors linked to their lines in the checked-out commit, a score per file, and a section that shrinks to fit
/// GitHub's 1 MiB a step.
/// </summary>
public class StepSummaryTests
{
    private static readonly string Workspace = Path.Combine(Path.GetTempPath(), "ws");

    private static readonly GitHubActionsRun Gh = new(
        StepSummary: "summary.md", RuntimeToken: null, ResultsUrl: null, ServerUrl: "https://github.com",
        Repository: "acme/calc", RunId: "42", Sha: "abc123", Workspace: Workspace);

    private static Mutant Sourced(int id, string file, int line, string span = "a + b", string replacement = "a - b",
        string op = "Arithmetic", string? disabled = null) => new()
    {
        Id = id,
        Disabled = disabled,
        DeclaringType = "Calc",
        MethodName = "Add",
        Operator = op,
        Symbol = "+  ->  -",
        Replacement = replacement,
        Source = new SourceInfo(Path.Combine(Workspace, file), line, 16, line, 16 + span.Length,
            $"        return {span};"),
    };

    private static RunOutcome Outcome(params (Mutant M, MutantStatus Status)[] mutants)
    {
        var ledger = new VerdictLedger();
        foreach (var (m, status) in mutants)
        {
            ledger.Record(m.Id, status);
        }

        return ledger.Snapshot([.. mutants.Select(x => x.M)]);
    }

    private static string Render(RunOutcome o, int? thresholdBreak = null, string? reportUrl = null,
        SummaryTip tip = SummaryTip.None, Func<Mutant, string>? targetOf = null, long room = StepSummary.MaxBytes,
        string? footer = null) =>
        StepSummary.Render(o, Summary(o, thresholdBreak) with { TotalS = 72 }, "Calc.dll", targetOf, Gh, reportUrl,
            tip, room, footer)!;

    [Test]
    public async Task The_heading_carries_the_score_graded_as_the_console_grades_it()
    {
        var md = Render(Outcome(
            (Sourced(1, "src/Calc.cs", 10), MutantStatus.Killed),
            (Sourced(2, "src/Calc.cs", 11), MutantStatus.Killed),
            (Sourced(3, "src/Calc.cs", 12), MutantStatus.Killed),
            (Sourced(4, "src/Calc.cs", 13), MutantStatus.Survived)));

        await Assert.That(md).StartsWith("### 🟡 Mutato: 75.0% — Calc.dll");
        await Assert.That(md).Contains(
            "**4** mutants in **1m 12s**: **3** killed · **1** survived · **0** no coverage");
    }

    [Test]
    public async Task Deadline_guard_kills_count_among_the_kills_by_timeout()
    {
        var o = Outcome(
            (Sourced(1, "src/Calc.cs", 10), MutantStatus.Killed),
            (Sourced(2, "src/Calc.cs", 11), MutantStatus.Killed),
            (Sourced(3, "src/Calc.cs", 12), MutantStatus.Killed));
        var md = StepSummary.Render(o, Summary(o, null) with { TimeoutCoop = 1, TimeoutGuard = 2 }, "Calc.dll", null,
            Gh, null, SummaryTip.None, StepSummary.MaxBytes)!;

        await Assert.That(md).Contains("**3** killed (3 by timeout)");
    }

    [Test]
    public async Task A_score_that_clears_a_lone_break_reads_as_a_pass()
    {
        var md = Render(Outcome(
            (Sourced(1, "src/Calc.cs", 10), MutantStatus.Killed),
            (Sourced(2, "src/Calc.cs", 11), MutantStatus.Killed)), thresholdBreak: 100);

        await Assert.That(md).StartsWith("### 🟢 Mutato: 100.0% · at/above break (100%) — Calc.dll");
    }

    [Test]
    public async Task A_mutant_left_unscored_by_a_run_that_finished_is_called_out()
    {
        var md = Render(Outcome(
            (Sourced(1, "src/Calc.cs", 10), MutantStatus.Killed),
            (Sourced(2, "src/Calc.cs", 11), MutantStatus.Pending)));

        await Assert.That(md).Contains(
            "> [!WARNING]\n> 1 of 2 mutants were never scored, so the score leaves them out.".ReplaceLineEndings());
    }

    [Test]
    public async Task A_score_below_break_says_so_and_names_the_exit_code()
    {
        var md = Render(Outcome(
            (Sourced(1, "src/Calc.cs", 10), MutantStatus.Killed),
            (Sourced(2, "src/Calc.cs", 11), MutantStatus.Survived)), thresholdBreak: 80);

        await Assert.That(md).StartsWith("### 🔴 Mutato: 50.0% · below break (80%) · exit 2 — Calc.dll");
    }

    [Test]
    public async Task A_survivor_links_to_its_line_in_the_checked_out_commit_and_shows_the_change()
    {
        var md = Render(Outcome(
            (Sourced(1, "src/Calc.cs", 10), MutantStatus.Killed),
            (Sourced(2, "src/Calc.cs", 12, "x > 0", "x >= 0", "Relational"), MutantStatus.Survived)));

        await Assert.That(md).Contains("<details open>\n<summary>1 surviving mutant: changes no test noticed</summary>"
            .ReplaceLineEndings());
        await Assert.That(md).Contains(
            "| [src/Calc.cs:12](https://github.com/acme/calc/blob/abc123/src/Calc.cs#L12) | <code>x &gt; 0</code> → <code>x &gt;= 0</code> | Relational |");
    }

    [Test]
    public async Task Mutants_a_disable_comment_took_out_are_counted_and_listed_with_their_reason()
    {
        // A gated CI run shows what it left out of the score.
        var o = Outcome((Sourced(1, "src/Calc.cs", 10), MutantStatus.Killed)) with
        {
            Disabled = [Sourced(2, "src/Calc.cs", 12, "x > 0", "x >= 0", "Relational", disabled: "a | b")],
        };

        var md = Render(o);

        await Assert.That(md).Contains(
            "**1** mutants in **1m 12s**: **1** killed · **0** survived · **0** no coverage · 1 ignored (not in the score)");
        await Assert.That(md).StartsWith("### 🟢 Mutato: 100.0%");
        await Assert.That(md).Contains(
            "<details>\n<summary>1 ignored mutant: taken out by disable comments</summary>"
                .ReplaceLineEndings());
        await Assert.That(md).Contains(
            "| [src/Calc.cs:12](https://github.com/acme/calc/blob/abc123/src/Calc.cs#L12) | <code>x &gt; 0</code> → <code>x &gt;= 0</code> | a &#124; b |");
    }

    [Test]
    public async Task A_pipe_in_the_code_does_not_end_the_table_cell()
    {
        var md = Render(Outcome((Sourced(1, "src/Calc.cs", 10, "a || b", "a && b", "Logical"), MutantStatus.Survived)));

        await Assert.That(md).Contains("<code>a &#124;&#124; b</code> → <code>a &amp;&amp; b</code>");
    }

    [Test]
    public async Task A_removed_statement_reads_as_removed()
    {
        var md = Render(Outcome((Sourced(1, "src/Calc.cs", 10, "Log(x);", "", "Statement"), MutantStatus.Survived)));

        await Assert.That(md).Contains("| <code>Log(x);</code> removed | Statement |");
    }

    [Test]
    public async Task The_files_are_scored_lowest_first()
    {
        var md = Render(Outcome(
            (Sourced(1, "src/Good.cs", 1), MutantStatus.Killed),
            (Sourced(2, "src/Bad.cs", 1), MutantStatus.Survived),
            (Sourced(3, "src/Bad.cs", 2), MutantStatus.NoCoverage),
            (Sourced(4, "src/Bad.cs", 3), MutantStatus.Killed)));

        var bad = md.IndexOf("| src/Bad.cs | 33.3% | 1 | 1 | 1 |", StringComparison.Ordinal);
        var good = md.IndexOf("| src/Good.cs | 100.0% | 1 | 0 | 0 |", StringComparison.Ordinal);
        await Assert.That(bad).IsGreaterThan(0);
        await Assert.That(good).IsGreaterThan(bad);
    }

    [Test]
    public async Task A_run_with_several_targets_scores_each()
    {
        var o = Outcome(
            (Sourced(1, "src/Core.cs", 1), MutantStatus.Killed),
            (Sourced(2, "src/Core.cs", 2), MutantStatus.Survived),
            (Sourced(3, "src/Extras.cs", 1), MutantStatus.Killed));
        var md = Render(o, targetOf: m => m.Id < 3 ? "Core.dll" : "Extras.dll");

        await Assert.That(md).Contains("| Core.dll | 50.0% | 1 | 1 | 0 |");
        await Assert.That(md).Contains("| Extras.dll | 100.0% | 1 | 0 | 0 |");
    }

    [Test]
    public async Task A_run_with_no_score_puts_no_percentage_in_its_tables()
    {
        var o = Outcome(
            (Sourced(1, "src/Core.cs", 1), MutantStatus.Killed),
            (Sourced(2, "src/Extras.cs", 1), MutantStatus.Killed));
        var md = StepSummary.Render(o, Summary(o, null) with { SystemicHardKills = 2 }, "Calc.dll",
            m => m.Id == 1 ? "Core.dll" : "Extras.dll", Gh, null, SummaryTip.None, StepSummary.MaxBytes)!;

        await Assert.That(md).StartsWith("### 🔴 Mutato: no score: all 2 warm run(s) were hard-killed");
        await Assert.That(md).Contains("| Core.dll | — | 1 | 0 | 0 |");
        await Assert.That(md).Contains("| src/Core.cs | — | 1 | 0 | 0 |");
        await Assert.That(md).DoesNotContain("100.0%");
    }

    [Test]
    public async Task The_uploaded_report_is_linked_and_only_the_pull_request_gets_a_tip()
    {
        var o = Outcome((Sourced(1, "src/Calc.cs", 10), MutantStatus.Killed));

        var linked = Render(o, reportUrl: "https://github.com/acme/calc/actions/runs/42/artifacts/7");
        await Assert.That(linked).StartsWith(
            "### 🟢 Mutato: 100.0% — Calc.dll · [View report](https://github.com/acme/calc/actions/runs/42/artifacts/7)");
        await Assert.That(linked).DoesNotContain("[!TIP]");
        // No report uploaded and no tip asked for: the summary doesn't suggest the step that would upload one.
        await Assert.That(Render(o)).DoesNotContain("[!TIP]");

        var both = StepSummary.Render(o, Summary(o, null), "Calc.dll", null, Gh,
            "https://github.com/acme/calc/actions/runs/42/artifacts/7", SummaryTip.None, StepSummary.MaxBytes,
            pullRequestUrl: "https://github.com/acme/calc/pull/9/artifacts/1")!;
        await Assert.That(both).StartsWith(
            "### 🟢 Mutato: 100.0% — Calc.dll · [View report](https://github.com/acme/calc/actions/runs/42/artifacts/7) · [On the pull request](https://github.com/acme/calc/pull/9/artifacts/1)");
        var tip = Render(o, tip: SummaryTip.PullRequest);
        await Assert.That(tip).Contains($"[how]({StepSummary.PullRequestDocsUrl})");
        await Assert.That(tip.Split("[!TIP]")).Count().IsEqualTo(2);
    }

    [Test]
    public async Task The_footer_is_kept_when_the_section_shrinks_to_its_headline()
    {
        var o = Outcome([
            .. Enumerable.Range(1, 50).Select(i => (Sourced(i, "src/Calc.cs", i), MutantStatus.Survived))
        ]);
        const string footer = "<sub>From workflow run [42](https://github.com/acme/calc/actions/runs/42).</sub>";

        await Assert.That(Render(o, footer: footer)).EndsWith(footer + Environment.NewLine + Environment.NewLine);
        await Assert.That(Render(o, footer: footer, room: 600)).Contains(footer);
    }

    [Test]
    public async Task Past_a_hundred_survivors_the_rest_are_counted()
    {
        var o = Outcome([
            .. Enumerable.Range(1, 130).Select(i => (Sourced(i, "src/Calc.cs", i), MutantStatus.Survived))
        ]);
        var md = Render(o);

        await Assert.That(md.Split('\n').Count(l => l.StartsWith("| [src/Calc.cs:", StringComparison.Ordinal)))
            .IsEqualTo(100);
        await Assert.That(md).Contains("…and 30 more in the HTML report.");
    }

    [Test]
    public async Task A_section_that_would_not_fit_drops_its_tables_then_all_but_its_headline()
    {
        var o = Outcome([
            .. Enumerable.Range(1, 130).Select(i => (Sourced(i, $"src/File{i}.cs", i), MutantStatus.Survived))
        ]);
        var full = Render(o);
        var fullBytes = Encoding.UTF8.GetByteCount(full);

        var brief = Render(o, room: fullBytes - 1);
        await Assert.That(brief).DoesNotContain("Score by file");
        await Assert.That(brief).Contains("…and 110 more in the HTML report.");

        var headline = Render(o, room: 400);
        await Assert.That(headline).StartsWith("### ");
        await Assert.That(headline).DoesNotContain("<details>");
        await Assert.That(Encoding.UTF8.GetByteCount(headline)).IsLessThanOrEqualTo(400);

        await Assert.That(
            StepSummary.Render(o, Summary(o, null), "Calc.dll", null, Gh, null, SummaryTip.None, room: 10)).IsNull();
    }

    [Test]
    public async Task A_file_outside_the_workspace_is_not_linked()
    {
        var outside = Path.Combine(Path.GetTempPath(), "elsewhere", "Calc.cs");
        await Assert.That(Gh.SourceUrl(outside, 3)).IsNull();
        await Assert.That(Gh.SourceUrl(Path.Combine(Workspace, "src", "My Calc.cs"), 3))
            .IsEqualTo("https://github.com/acme/calc/blob/abc123/src/My%20Calc.cs#L3");
    }

    [Test]
    public async Task A_file_in_a_symlinked_workspace_is_linked_however_its_path_is_spelled()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // creating a link needs a right most accounts lack
        }

        var dir = Directory.CreateTempSubdirectory("mutato-workspace-").FullName;
        try
        {
            var real = Directory.CreateDirectory(Path.Combine(dir, "real")).FullName;
            var link = Path.Combine(dir, "link");
            Directory.CreateSymbolicLink(link, real);
            var gh = Gh with { Workspace = link };

            foreach (var root in new[] { real, link })
            {
                await Assert.That(gh.RepoPath(Path.Combine(root, "src", "Calc.cs"))).IsEqualTo("src/Calc.cs");
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    [Arguments(30, "30s")]
    [Arguments(72, "1m 12s")]
    [Arguments(3_725, "1h 2m")]
    public async Task Durations_read_as_a_person_says_them(double seconds, string expected)
    {
        await Assert.That(StepSummary.Duration(seconds)).IsEqualTo(expected);
    }
}
