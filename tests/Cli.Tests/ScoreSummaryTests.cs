using System.Globalization;
using System.Text.Json;
using Mutato;
using Mutato.Cli;
using static Cli.Tests.ExitCodeTests;

namespace Cli.Tests;

/// <summary>
/// Past a 10% NoCoverage share the summary names the files holding the untested mutants.
/// The single mutation score counts NoCoverage as survived (matching Stryker / mutation-testing-elements).
/// Fluent <c>return this → null</c> survivors fold into one row per file.
/// The numbers are a real sweep's (docs/REALWORLD-OSS-SWEEP-2026-11.md).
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

    private static RunSummary Stateless(int? brk = null) =>
        Summary(Outcome(655, 76, noCoverage: 241), brk) with { Untested = StatelessUntested };

    private static string? Row(string[] lines, string label) =>
        lines.SingleOrDefault(l => l.StartsWith($"  {label} ", StringComparison.Ordinal));

    [Test]
    public async Task A_skipped_default_recheck_is_named_beside_the_score_with_its_flag()
    {
        // "recheck: skipped — the coverage pass took 73s" must not scroll away mid-run, on the slow suites
        // where first-touch survivors are likeliest.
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
    public async Task A_large_untested_share_names_the_files_and_counts_in_the_score()
    {
        var lines = Lines(Stateless());

        await Assert.That(lines[0]).IsEqualTo("  score     67.4%");
        await Assert.That(lines[1]).IsEqualTo(
            "  untested  241 of 972 mutants (25%) have no covering test — StateConfiguration.Async.cs 100, "
            + "StateConfiguration.cs 94, StateMachine.cs 10, +5 more files");
        // NoCoverage counts as survived: 67.4% is below an 80% break gate.
        await Assert.That(Lines(Stateless(brk: 80))[0]).IsEqualTo(
            "  score     67.4% · below break (80%) · exit 2");
        await Assert.That(RunReport.ExitCode(Outcome(655, 76, noCoverage: 241), aborted: false, thresholdBreak: 80))
            .IsEqualTo(2);
    }

    [Test]
    public async Task At_or_above_high_shows_the_high_verdict()
    {
        var s = Summary(Outcome(90, 10), null) with { ThresholdHigh = 80 };

        await Assert.That(Lines(s)[0]).IsEqualTo("  score     90.0% · at/above high (80%)");
    }

    [Test]
    public async Task A_score_that_clears_a_lone_break_reads_as_a_pass()
    {
        // With no high, break is the one bar the run was given: clearing it is a pass, not "between thresholds".
        var perfect = Summary(Outcome(100, 0), 100);
        await Assert.That(SummaryRenderer.ScoreStyle(perfect)).IsEqualTo(("green", "at/above break (100%)"));
        await Assert.That(Lines(perfect)[0]).IsEqualTo("  score     100.0% · at/above break (100%)");
        await Assert.That(SummaryRenderer.ScoreStyle(Summary(Outcome(70, 30), 60)))
            .IsEqualTo(("green", "at/above break (60%)"));

        // A high still grades what lies between the two.
        await Assert.That(SummaryRenderer.ScoreStyle(Summary(Outcome(70, 30), 60) with { ThresholdHigh = 80 }))
            .IsEqualTo(("gold", "between thresholds"));
    }

    [Test]
    public async Task A_lone_high_grades_below_it_as_the_html_report_does()
    {
        // No break: the default low (60) still parts amber from red, as it does in the HTML report.
        await Assert.That(SummaryRenderer.ScoreStyle(Summary(Outcome(70, 30), null) with { ThresholdHigh = 90 }))
            .IsEqualTo(("gold", "below high (90%)"));
        await Assert.That(SummaryRenderer.ScoreStyle(Summary(Outcome(50, 50), null) with { ThresholdHigh = 90 }))
            .IsEqualTo(("red", "below high (90%)"));
    }

    [Test]
    public async Task The_html_report_grades_by_the_runs_thresholds()
    {
        var o = Outcome(100, 0);
        using var breakOnly = Payload(HtmlReport.Render(o, "Probe.dll", TimeProvider.System, thresholdBreak: 100));
        using var both = Payload(HtmlReport.Render(o, "Probe.dll", TimeProvider.System, high: 90, thresholdBreak: 70));
        using var none = Payload(HtmlReport.Render(o, "Probe.dll", TimeProvider.System));

        static (int, int) Grades(JsonDocument d) => (d
                .RootElement
                .GetProperty("thresholds")
                .GetProperty("high")
                .GetInt32(),
            d.RootElement.GetProperty("thresholds").GetProperty("low").GetInt32());

        await Assert.That(Grades(breakOnly)).IsEqualTo((100, 100));
        await Assert.That(Grades(both)).IsEqualTo((90, 70));
        await Assert.That(Grades(none)).IsEqualTo((80, 60));
    }

    [Test]
    public async Task A_small_untested_share_names_nothing()
    {
        // 98 of 3,037 (3%).
        var lines = Lines(Summary(Outcome(2775, 164, noCoverage: 98), null));

        await Assert.That(lines[0]).IsEqualTo("  score     91.4%");
        await Assert.That(Row(lines, "untested")).IsNull();
    }

    [Test]
    public async Task Only_an_empty_run_passes_the_gate_unmeasured()
    {
        await Assert.That(Lines(Summary(Outcome(94, 6), null))[0]).IsEqualTo("  score     94.0%");
        // A --since diff touching only uncovered lines scores 0% and fails a positive break gate.
        var uncovered = Outcome(0, 0, noCoverage: 5);
        await Assert.That(Lines(Summary(uncovered, null))[0]).IsEqualTo("  score     0.0%");
        await Assert.That(RunReport.ExitCode(uncovered, aborted: false, thresholdBreak: 80)).IsEqualTo(2);
        // Only an empty scope has nothing to measure.
        await Assert.That(RunReport.ExitCode(RunOutcome.Empty, aborted: false, thresholdBreak: 80)).IsEqualTo(0);
        await Assert.That(Lines(Summary(RunOutcome.Empty, 80))[0]).IsEqualTo("  score     0.0% · no mutants");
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
        await Assert.That(o.Score).IsEqualTo(20.0);
    }

    [Test]
    public async Task The_report_row_counts_the_grouped_fluent_returns()
    {
        var s = Stateless() with { HtmlPath = "report.html", FluentGrouped = 17 };

        await Assert.That(Row(Lines(s), "report")).IsEqualTo(
            "  report    report.html · 76 survivors inside, 17 of them fluent returns grouped by file");
    }

    [Test]
    public async Task The_report_row_counts_the_grouped_repeated_calls()
    {
        var s = Stateless() with { HtmlPath = "report.html", FluentGrouped = 17, TableGrouped = 40 };

        await Assert.That(Row(Lines(s), "report")).IsEqualTo(
            "  report    report.html · 76 survivors inside, 17 of them fluent returns grouped by file"
            + ", 40 of them in repeated calls grouped by table");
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
        await Assert.That(MutantIdioms.Groups(o.Survivors).Single().Count()).IsEqualTo(3);
    }

    [Test]
    public async Task The_text_dump_prints_each_table_of_repeated_calls_as_one_entry()
    {
        const string first = "repeated-call:10:Map";
        const string second = "repeated-call:30:this.Names.Add";
        var o = Survivors(
            Sourced(1, "Mapper.cs", 10, first),
            Sourced(2, "Mapper.cs", 11, first),
            Sourced(3, "Mapper.cs", 30, second),
            Sourced(4, "Mapper.cs", 31, second),
            Sourced(5, "Mapper.cs", 31, second),
            Sourced(6, "Mapper.cs", 50, MutantIdioms.FluentReturn));

        var dump = MutantPresenter.RenderReport([.. o.Survivors], o);

        await Assert.That(dump).Contains("   2× in repeated Map(…) calls [SURVIVED]  lines 10, 11");
        await Assert.That(dump).Contains("   3× in repeated this.Names.Add(…) calls [SURVIVED]  lines 30, 31");
        await Assert.That(dump).Contains("#6 ");
        await Assert.That(dump).DoesNotContain("#1 ");
        await Assert.That(MutantIdioms.RepeatedCallee(MutantIdioms.FluentReturn)).IsNull();
    }

    [Test]
    public async Task A_file_two_targets_compile_has_its_groups_counted_for_each()
    {
        const string table = "repeated-call:10:Map";
        var o = Survivors(
            Sourced(1, "Shared.cs", 10, table),
            Sourced(2, "Shared.cs", 11, table),
            Sourced(3, "Shared.cs", 10, table));

        // One survivor alone in the second target's listing of the file is just a row there.
        var perTarget = MutantIdioms.Groups(o.Survivors, m => m.Id < 3 ? "A.dll" : "B.dll");
        await Assert.That(perTarget.Single().Select(m => m.Id)).IsEquivalentTo(new[] { 1, 2 });
        await Assert.That(MutantIdioms.Groups(o.Survivors).Single().Count()).IsEqualTo(3);
    }

    [Test]
    public async Task A_systemic_run_shows_no_score_and_says_why()
    {
        // Every warm run hard-killed with no test running, all of them Killed. 100.0% would be a lie.
        var s = Summary(Outcome(23, 0), null) with { SystemicHardKills = 23 };
        var lines = Lines(s);

        await Assert.That(lines[0]).IsEqualTo("  score     " + RunSummary.SystemicNoteFor(23) + " · exit 1");
        await Assert.That(string.Join("\n", lines)).DoesNotContain("100.0%");
        await Assert.That(Row(lines, "trust")).Contains("every warm run was hard-killed with no test running");
        await Assert.That(SummaryRenderer.MeasuredScore(s).Measured).IsFalse();
    }

    [Test]
    public async Task Hard_kills_re_scored_alone_are_a_trust_row()
    {
        // Eight lanes' hard kills, read again alone.
        var s = Summary(Outcome(18, 25), null) with { Alone = new AloneRescoreTally(26, 2, 11, 15, 0, 0, 0) };
        var row = Row(Lines(s), "trust");

        await Assert.That(row).IsNotNull();
        await Assert.That(row!).Contains("26 kill(s) re-scored alone, 11 flipped to survived");
        await Assert.That(row!).Contains("26 hard-killed (2 before any test of theirs started)");
        await Assert.That(row!).Contains("11 survived, 15 killed by a failing test, 0 hung again");
        await Assert.That(Row(Lines(Summary(Outcome(18, 25), null)), "trust")).IsNull();
        // Some held kills never ran again (the streak stop): the row says how many did.
        var stopped = Row(Lines(Summary(Outcome(18, 25), null) with
        {
            Alone = new AloneRescoreTally(7, 0, 0, 0, 5, 0, 2)
        }),
            "trust");
        await Assert.That(stopped!).Contains("7 kill(s) held, 5 re-scored alone, 0 flipped to survived");
    }

    [Test]
    public async Task A_systemic_runs_html_payload_carries_no_score()
    {
        var src = Path.Combine(dir, "Builder.cs");
        File.WriteAllLines(src, [.. Enumerable.Range(1, 5).Select(_ => "        return this;")]);
        var ledger = new VerdictLedger();
        var m = Sourced(1, src, 2);
        ledger.Record(m.Id, MutantStatus.Killed);

        using var systemic = Payload(HtmlReport.Render(ledger.Snapshot([m]), "Probe.dll", TimeProvider.System,
            noScore: RunSummary.SystemicNoteFor(1)));
        using var plain = Payload(HtmlReport.Render(ledger.Snapshot([m]), "Probe.dll", TimeProvider.System));

        await Assert.That(systemic.RootElement.GetProperty("noScore").GetString()).IsEqualTo(
            RunSummary.SystemicNoteFor(1));
        await Assert.That(plain.RootElement.TryGetProperty("noScore", out _)).IsFalse();
    }

    [Test]
    public async Task The_html_payload_carries_the_idiom()
    {
        var src = Path.Combine(dir, "Builder.cs");
        File.WriteAllLines(src, [.. Enumerable.Range(1, 12).Select(_ => "        return this;")]);
        var o = Survivors(Sourced(1, src, 3, MutantIdioms.FluentReturn), Sourced(2, src, 7, MutantIdioms.FluentReturn));

        using var doc = Payload(HtmlReport.Render(o, "Probe.dll", TimeProvider.System));

        var mutants = doc.RootElement.GetProperty("files")[0].GetProperty("mutants");
        await Assert.That(mutants.EnumerateArray().All(m => m.GetProperty("idiom").GetString() == "fluent-return"))
            .IsTrue();
        await Assert.That(doc.RootElement.TryGetProperty("basis", out _)).IsFalse();
    }

    [Test]
    public async Task The_html_header_counts_come_from_the_run_not_the_listed_mutants()
    {
        // A scored mutant with no source location isn't listed in the report, but the gate counts it, so the
        // header has to: here 1 killed and 1 uncovered, of which only the killed one is listed.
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

        using var doc = Payload(
            HtmlReport.Render(ledger.Snapshot([listed, unlisted]), "Probe.dll", TimeProvider.System));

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

        using var doc = Payload(
            HtmlReport.Render(o, "A.dll + 1", TimeProvider.System, targetOf: m => m.Id < 3 ? "A.dll" : "B.dll"));
        using var single = Payload(HtmlReport.Render(o, "A.dll", TimeProvider.System));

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
        // First-touch survivors left warm past the reroute budget are often really killed. They leave the survivor
        // count and the score, and are named apart; a first-touch kill (mutant 1) is still a kill.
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
        await Assert.That(RunReport.ExitCode(o, aborted: false, thresholdBreak: 70)).IsEqualTo(ExitCodes.Completed);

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
        // untested share, not 1 of 2.
        var reached = Lines(Summary(Outcome(1, 0, noCoverage: 1), null) with { Unverified = 98 });
        await Assert.That(Row(reached, "untested")).IsNull();

        // Only unverified survivors left: no verified score, and no pass of a positive break either. The line says
        // why; a zero break still passes.
        var onlyUnverified = ledger.Snapshot(catalog.Skip(8).ToList(), new HashSet<int> { 9, 10, 11, 12 });
        await Assert.That((onlyUnverified.Killed, onlyUnverified.Survived, onlyUnverified.Unverified)).IsEqualTo(
            (0, 0, 4));
        await Assert.That(RunReport.ExitCode(onlyUnverified, aborted: false, thresholdBreak: 60))
            .IsEqualTo(ExitCodes.BelowBreak);
        await Assert.That(RunReport.ExitCode(onlyUnverified, aborted: false, thresholdBreak: 0))
            .IsEqualTo(ExitCodes.Completed);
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

    internal static JsonDocument Payload(string html)
    {
        const string marker = "window.REPORT=";
        int start = html.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        int end = html.IndexOf(";</script>", start, StringComparison.Ordinal);
        return JsonDocument.Parse(html[start..end]);
    }
}
