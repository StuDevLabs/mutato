using System.Globalization;
using System.Text.Json;
using Mutato;
using Mutato.Cli;
using static Cli.Tests.ExitCodeTests;

namespace Cli.Tests;

/// <summary>
/// #575: the covered score alone read "nice and tight" on Stateless (89.6%) while a quarter of its mutants had no
/// covering test (67.4% counting them, Stryker's headline). The summary prints both scores; past a 10%
/// NoCoverage share it qualifies a good verdict with "where tested" and names the untested files.
/// <c>thresholds.basis: "all"</c> moves the verdict and the break gate onto the all-mutants score, as Stryker's
/// thresholds read it. Fluent <c>return this → null</c> survivors fold into one row per file.
/// The numbers are the Nov 2026 sweep's (docs/REALWORLD-OSS-SWEEP-2026-11.md).
/// </summary>
public class ScoreSummaryTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-score-summary-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    private static readonly IReadOnlyList<(string, int)> StatelessUntested =
    [
        ("/src/Stateless/StateConfiguration.Async.cs", 100), ("/src/Stateless/StateConfiguration.cs", 94),
        ("/src/Stateless/StateMachine.cs", 10), ("/src/Stateless/A.cs", 9), ("/src/Stateless/B.cs", 9),
        ("/src/Stateless/C.cs", 9), ("/src/Stateless/D.cs", 8), ("/src/Stateless/E.cs", 2),
    ];

    // The exact-text asserts need "89.6", not the host's "89,6".
    private static string[] Lines(RunSummary s)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            return [.. SummaryRenderer.Render(s, color: false)];
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static RunSummary Stateless(int? brk = null, ScoreBasis basis = ScoreBasis.Covered) =>
        Summary(Outcome(655, 76, noCoverage: 241), brk) with { Basis = basis, Untested = StatelessUntested };

    private static string? Row(string[] lines, string label) =>
        lines.SingleOrDefault(l => l.StartsWith($"  {label} ", StringComparison.Ordinal));

    [Test]
    public async Task A_skipped_default_recheck_is_named_beside_the_score_with_its_flag()
    {
        // #614, Parlot: "recheck: skipped — the coverage pass took 73s" scrolled away mid-run, on the slow suites
        // where first-touch survivors (#611) are likeliest.
        var lines = Lines(Summary(Outcome(900, 40), null) with { RecheckSkippedS = 73.4 });

        await Assert.That(lines[1]).IsEqualTo(
            "  recheck   skipped (coverage pass 73s) — mutants that only run on first touch may be among the 40 "
            + "survivors; --recheck checks, for ~73s more");
    }

    [Test]
    public async Task A_skipped_recheck_says_nothing_when_nothing_survived_or_it_ran()
    {
        await Assert.That(Row(Lines(Summary(Outcome(900, 0), null) with { RecheckSkippedS = 73 }), "recheck")).IsNull();
        await Assert.That(Row(Lines(Summary(Outcome(900, 40), null)), "recheck")).IsNull();
    }

    [Test]
    public async Task A_large_untested_share_qualifies_the_verdict_and_names_the_files()
    {
        var lines = Lines(Stateless());

        await Assert.That(lines[0]).IsEqualTo(
            "  score     89.6% covered · nice and tight where tested · 67.4% of all mutants (241 no-cover)");
        await Assert.That(lines[1]).IsEqualTo(
            "  untested  241 of 972 mutants (25%) have no covering test — StateConfiguration.Async.cs 100, "
            + "StateConfiguration.cs 94, StateMachine.cs 10, +5 more files");
        // The gate stays on the covered score: 67.4% is under 80 but this run clears it.
        await Assert.That(lines[0]).DoesNotContain("below break");
        await Assert.That(ExitCodes.ForReport(Outcome(655, 76, noCoverage: 241), aborted: false, thresholdBreak: 80))
            .IsEqualTo(0);
    }

    [Test]
    public async Task At_or_above_high_is_qualified_the_same_way()
    {
        var s = Stateless() with { ThresholdHigh = 80 };

        await Assert.That(Lines(s)[0]).Contains("at/above high (80%) where tested");
    }

    [Test]
    public async Task A_small_untested_share_leaves_the_verdict_alone_and_names_nothing()
    {
        // FluentValidation: 98 of 3,037 (3%).
        var lines = Lines(Summary(Outcome(2775, 164, noCoverage: 98), null));

        await Assert.That(lines[0]).IsEqualTo(
            "  score     94.4% covered · nice and tight · 91.4% of all mutants (98 no-cover)");
        await Assert.That(Row(lines, "untested")).IsNull();
    }

    [Test]
    public async Task One_score_prints_when_the_two_are_the_same_or_one_is_empty()
    {
        await Assert.That(Lines(Summary(Outcome(94, 6), null))[0]).IsEqualTo(
            "  score     94.0% covered · nice and tight");
        // Nothing covered: "no covered mutants" already says it, and 0% of all adds nothing.
        var none = Lines(Summary(Outcome(0, 0, noCoverage: 3), null));
        await Assert.That(none[0]).IsEqualTo("  score     0.0% covered · no covered mutants");
    }

    [Test]
    public async Task Basis_all_leads_with_the_all_mutants_score_and_gates_on_it()
    {
        var lines = Lines(Stateless(brk: 80, basis: ScoreBasis.All));

        await Assert.That(lines[0]).IsEqualTo(
            "  score     67.4% of all mutants · below break (80%) · exit 2 · 89.6% covered (241 no-cover)");
        await Assert.That(Row(lines, "untested")).IsNotNull();
        await Assert.That(ExitCodes.ForReport(
                Outcome(655, 76, noCoverage: 241), aborted: false, thresholdBreak: 80, ScoreBasis.All))
            .IsEqualTo(2);
        // The all-mutants score already counts the untested mutants, so its verdict isn't qualified.
        await Assert.That(Lines(Stateless(basis: ScoreBasis.All))[0])
            .IsEqualTo("  score     67.4% of all mutants · room to grow · 89.6% covered (241 no-cover)");
    }

    [Test]
    public async Task On_basis_all_only_an_empty_run_passes_the_gate_unmeasured()
    {
        // A --since diff touching only uncovered lines: no measurement on the covered basis, 0% on all.
        var uncovered = Outcome(0, 0, noCoverage: 5);
        await Assert.That(ExitCodes.ForReport(uncovered, aborted: false, thresholdBreak: 80)).IsEqualTo(0);
        await Assert.That(ExitCodes.ForReport(uncovered, aborted: false, thresholdBreak: 80, ScoreBasis.All))
            .IsEqualTo(2);
        await Assert.That(ExitCodes.ForReport(RunOutcome.Empty, aborted: false, thresholdBreak: 80, ScoreBasis.All))
            .IsEqualTo(0);
        await Assert.That(Lines(Summary(RunOutcome.Empty, 80) with { Basis = ScoreBasis.All })[0])
            .IsEqualTo("  score     0.0% of all mutants · no mutants");
    }

    [Test]
    public async Task The_basis_parses_covered_and_all_in_any_case_and_nothing_else()
    {
        await Assert.That(ScoreBases.TryParse(null, out var none) && none == ScoreBasis.Covered).IsTrue();
        await Assert.That(ScoreBases.TryParse("Covered", out var c) && c == ScoreBasis.Covered).IsTrue();
        await Assert.That(ScoreBases.TryParse("ALL", out var a) && a == ScoreBasis.All).IsTrue();
        await Assert.That(ScoreBases.TryParse("most", out _)).IsFalse();
    }

    [Test]
    public async Task An_unknown_basis_from_the_flag_or_the_config_is_refused_with_exit_1()
    {
        var empty = Path.Combine(dir, "empty.json");
        File.WriteAllText(empty, "{}");
        var bad = Path.Combine(dir, "bad.json");
        File.WriteAllText(bad, """{ "thresholds": { "basis": "most" } }""");

        await Assert.That(await CliApp.RunAsync(["--threshold-basis", "most", "--config", empty])).IsEqualTo(1);
        await Assert.That(await CliApp.RunAsync(["--config", bad])).IsEqualTo(1);
    }

    [Test]
    public async Task Untested_files_are_ranked_by_their_no_coverage_count()
    {
        var ledger = new VerdictLedger();
        var catalog = new List<Mutant>();
        foreach (var (file, status) in new[]
        {
            ("a.cs", MutantStatus.NoCoverage),
            ("b.cs", MutantStatus.NoCoverage),
            ("b.cs", MutantStatus.NoCoverage),
            ("b.cs", MutantStatus.Survived),
            ("c.cs", MutantStatus.Killed),
        })
        {
            catalog.Add(Sourced(catalog.Count + 1, file, 1));
            ledger.Record(catalog.Count, status);
        }

        var o = ledger.Snapshot(catalog);

        await Assert.That(o.UntestedByFile()).IsEquivalentTo(new[] { ("b.cs", 2), ("a.cs", 1) });
        await Assert.That(o.ScoreAll).IsEqualTo(20.0);
    }

    [Test]
    public async Task The_report_row_counts_the_grouped_fluent_returns()
    {
        var s = Stateless() with { HtmlPath = "report.html", FluentGrouped = 17 };

        await Assert.That(Row(Lines(s), "report")).IsEqualTo(
            "  report    report.html · 76 survivors inside, 17 of them fluent returns grouped by file");
    }

    private static Mutant Sourced(int id, string file, int line, string? idiom = null) => new()
    {
        Id = id,
        DeclaringType = "Builder",
        MethodName = "Add",
        Operator = "Return",
        Symbol = "return e -> return null",
        Replacement = "null",
        Idiom = idiom,
        Source = new SourceInfo(file, line, 16, line, 20, "        return this;"),
    };

    private static RunOutcome Survivors(params Mutant[] ms)
    {
        var ledger = new VerdictLedger();
        foreach (var m in ms)
        {
            ledger.Record(m.Id, MutantStatus.Survived);
        }
        return ledger.Snapshot(ms);
    }

    [Test]
    public async Task The_text_dump_prints_a_files_fluent_returns_as_one_entry()
    {
        var o = Survivors(
            Sourced(1, "Builder.cs", 30, MutantIdioms.FluentReturn),
            Sourced(2, "Builder.cs", 10, MutantIdioms.FluentReturn),
            Sourced(3, "Builder.cs", 20, MutantIdioms.FluentReturn),
            Sourced(4, "Builder.cs", 40),
            // One fluent return alone in its file is just a survivor.
            Sourced(5, "Other.cs", 5, MutantIdioms.FluentReturn));

        var dump = MutantPresenter.RenderReport([.. o.Survivors], o);

        await Assert.That(dump).Contains("   3× fluent return → null [SURVIVED]  lines 10, 20, 30");
        await Assert.That(dump).Contains("#4 ");
        await Assert.That(dump).Contains("#5 ");
        await Assert.That(dump).DoesNotContain("#1 ");
        await Assert.That(MutantIdioms.FluentGroups(o.Survivors).Single().Count()).IsEqualTo(3);
    }

    [Test]
    public async Task The_html_payload_carries_the_idiom_and_the_basis()
    {
        var src = Path.Combine(dir, "Builder.cs");
        File.WriteAllLines(src, [.. Enumerable.Range(1, 12).Select(_ => "        return this;")]);
        var o = Survivors(Sourced(1, src, 3, MutantIdioms.FluentReturn), Sourced(2, src, 7, MutantIdioms.FluentReturn));

        using var covered = Payload(HtmlReport.Render(o, "Probe.dll"));
        using var all = Payload(HtmlReport.Render(o, "Probe.dll", basis: ScoreBasis.All));

        var mutants = covered.RootElement.GetProperty("files")[0].GetProperty("mutants");
        await Assert.That(mutants.EnumerateArray().All(m => m.GetProperty("idiom").GetString() == "fluent-return"))
            .IsTrue();
        await Assert.That(covered.RootElement.TryGetProperty("basis", out _)).IsFalse();
        await Assert.That(all.RootElement.GetProperty("basis").GetString()).IsEqualTo("all");
    }

    [Test]
    public async Task The_html_header_counts_come_from_the_run_not_the_listed_mutants()
    {
        // A scored mutant with no source location isn't listed in the report, but the gate counts it, so the
        // header has to (CodeRabbit): here 1 killed and 1 uncovered, of which only the killed one is listed.
        var src = Path.Combine(dir, "Builder.cs");
        File.WriteAllLines(src, [.. Enumerable.Range(1, 5).Select(_ => "        return this;")]);
        var listed = Sourced(1, src, 2);
        var unlisted = new Mutant
        {
            Id = 2,
            DeclaringType = "Builder",
            MethodName = "Add",
            Operator = "Return",
            Symbol = "return e -> return null",
        };
        var ledger = new VerdictLedger();
        ledger.Record(1, MutantStatus.Killed);
        ledger.Record(2, MutantStatus.NoCoverage);

        using var doc = Payload(HtmlReport.Render(ledger.Snapshot([listed, unlisted]), "Probe.dll"));

        var totals = doc.RootElement.GetProperty("totals");
        await Assert.That(totals.GetProperty("killed").GetInt32()).IsEqualTo(1);
        await Assert.That(totals.GetProperty("survived").GetInt32()).IsEqualTo(0);
        await Assert.That(totals.GetProperty("noCoverage").GetInt32()).IsEqualTo(1);
        await Assert.That(doc.RootElement.GetProperty("files")[0].GetProperty("mutants").GetArrayLength()).IsEqualTo(1);
    }

    /// <summary>A run with several targets (ADR 0002) lists each target's files under it, and a source file compiled
    /// into both (a linked file) once per target, each with only that target's mutants.</summary>
    [Test]
    public async Task The_html_payload_lists_each_targets_files_under_it()
    {
        var linked = Path.Combine(dir, "Shared.cs");
        var own = Path.Combine(dir, "Own.cs");
        File.WriteAllLines(linked, [.. Enumerable.Range(1, 5).Select(_ => "        return this;")]);
        File.WriteAllLines(own, [.. Enumerable.Range(1, 5).Select(_ => "        return this;")]);
        var o = Survivors(Sourced(1, linked, 2), Sourced(2, own, 3), Sourced(3, linked, 2));

        using var doc = Payload(HtmlReport.Render(o, "A.dll + 1", targetOf: m => m.Id < 3 ? "A.dll" : "B.dll"));
        using var single = Payload(HtmlReport.Render(o, "A.dll"));

        var files = doc.RootElement.GetProperty("files").EnumerateArray()
            .Select(f => (Target: f.GetProperty("target").GetString(), Path: f.GetProperty("path").GetString(),
                Ids: string.Join(
                    ",",
                    f.GetProperty("mutants").EnumerateArray().Select(m => m.GetProperty("id").ToString()))))
            .ToList();
        await Assert.That(files).IsEquivalentTo(new List<(string?, string?, string)>
        {
            ("A.dll", "Own.cs", "2"),
            ("A.dll", "Shared.cs", "1"),
            ("B.dll", "Shared.cs", "3"),
        });
        // A run's only target writes no target at all, so its report reads as it always has.
        await Assert.That(single.RootElement.GetProperty("files").EnumerateArray()
            .Any(f => f.TryGetProperty("target", out _))).IsFalse();
    }

    [Test]
    public async Task First_touch_survivors_left_warm_leave_the_score_and_get_their_own_line()
    {
        // #682, Humanizer: 501 of its 2,124 survivors were first touch, left warm past the reroute budget, and 5 of 6
        // checked by hand were really killed. They leave the survivor count and the score, and are named apart; a
        // first-touch kill (#1) is still a kill.
        var ledger = new VerdictLedger();
        var catalog = Enumerable.Range(1, 12).Select(id => ExitCodeTests.M(id)).ToList();
        foreach (var m in catalog)
        {
            ledger.Record(m.Id, m.Id <= 8 ? MutantStatus.Killed : MutantStatus.Survived);
        }
        var o = ledger.Snapshot(catalog, new HashSet<int> { 1, 11, 12 });

        await Assert.That((o.Killed, o.Survived, o.Unverified)).IsEqualTo((8, 2, 2));
        await Assert.That(o.Score).IsEqualTo(80);
        // The gate reads the same score: 8 of 12 would be below a break of 70.
        await Assert.That(ExitCodes.ForReport(o, aborted: false, thresholdBreak: 70)).IsEqualTo(ExitCodes.Completed);

        var lines = Lines(Summary(o, null) with { Unverified = o.Unverified, HtmlPath = "report.html" });
        await Assert.That(Row(lines, "untrusted")).IsEqualTo(
            "  untrusted 2 survivors not verified: first touch, over the reroute budget — left out of the score and the "
            + "survivors; scope the run (--filter/--files) to decide them in a fresh process");
        await Assert.That(lines).Contains(l => l.StartsWith("            ◌ unverified    2  ", StringComparison.Ordinal)
            && l.EndsWith("first touch, not in the score", StringComparison.Ordinal));
        await Assert.That(lines).Contains(
            l => l.StartsWith("            ✗ survived      2  ", StringComparison.Ordinal));
        await Assert.That(Row(lines, "report")).EndsWith(" · 2 survivors inside · 2 unverified");

        // They are reached by the tests, so they count in the untested share's population: 1 no-cover of 100 is no
        // untested share, not 1 of 2 (CodeRabbit).
        var reached = Lines(Summary(Outcome(1, 0, noCoverage: 1), null) with { Unverified = 98 });
        await Assert.That(Row(reached, "untested")).IsNull();

        // Only unverified survivors left: no verified score, and no pass of a positive break either, as when they
        // counted (0%). The line says why; a zero break still passes (coordinator, CodeRabbit).
        var onlyUnverified = ledger.Snapshot(catalog.Skip(8).ToList(), new HashSet<int> { 9, 10, 11, 12 });
        await Assert.That((onlyUnverified.Killed, onlyUnverified.Survived, onlyUnverified.Unverified)).IsEqualTo(
            (0, 0, 4));
        await Assert.That(ExitCodes.ForReport(onlyUnverified, aborted: false, thresholdBreak: 60))
            .IsEqualTo(ExitCodes.BelowBreak);
        await Assert.That(ExitCodes.ForReport(onlyUnverified, aborted: false, thresholdBreak: 0))
            .IsEqualTo(ExitCodes.Completed);
        await Assert.That(ExitCodes.ForReport(onlyUnverified, aborted: false, thresholdBreak: 60, ScoreBasis.All))
            .IsEqualTo(ExitCodes.BelowBreak);
        var gated = Summary(onlyUnverified, 60) with { Unverified = onlyUnverified.Unverified };
        await Assert.That(SummaryRenderer.ScoreStyle(gated))
            .IsEqualTo(("red", "below break (60%) · no verified score: all 4 survivors are unverified · exit 2"));
        await Assert.That(SummaryRenderer.ScoreStyle(gated with { ThresholdBreak = null }))
            .IsEqualTo(("dim", "no verified score: all 4 survivors are unverified"));
        await Assert.That(Lines(gated)[0])
            .IsEqualTo("  score     below break (60%) · no verified score: all 4 survivors are unverified · exit 2");

        // Without any, nothing changes.
        var none = Lines(Summary(Outcome(8, 2), null));
        await Assert.That(Row(none, "untrusted")).IsNull();
        await Assert.That(none).DoesNotContain(l => l.Contains("unverified", StringComparison.Ordinal));
    }

    private static JsonDocument Payload(string html)
    {
        const string marker = "window.REPORT=";
        int start = html.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        int end = html.IndexOf(";</script>", start, StringComparison.Ordinal);
        return JsonDocument.Parse(html[start..end]);
    }
}
