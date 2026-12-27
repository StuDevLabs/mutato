using System.Text.Json;
using System.Text.Json.Nodes;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Held kills the alone pass stopped before reading. A busy machine could have made any of them, so they are reported
/// apart from the kills, count in no score, and leave nothing in the run history.
/// </summary>
public class UnconfirmedKillTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("mutato-unconfirmed").FullName;

    public void Dispose()
    {
        Directory.Delete(dir, recursive: true);
        GC.SuppressFinalize(this);
    }

    private static Mutant M(int id, string? file = null, bool isData = false) => new()
    {
        Id = id,
        DeclaringType = "Calc",
        MethodName = "Add",
        Operator = "Arithmetic",
        Symbol = "+  ->  -",
        Replacement = "a - b",
        IsData = isData,
        Source = file is null
            ? null
            : new SourceInfo(file, 1, 39, 1, 44, "class Calc { int Add(int a, int b) => a + b; }"),
    };

    private static HeldKill Held(Mutant m) => new(m, Envelope: 0, NoTest: false, Margin: m.Id,
        new Verdict(MutantStatus.Killed, 40, "cooperative timeout", Reason: "warm lane: cooperative timeout"),
        Hard: false, Tests: []);

    /// <summary>The alone pass over <paramref name="held"/>, each read confirming its kill, up to the streak
    /// stop.</summary>
    private static VerdictLedger AfterAlonePass(IReadOnlyList<HeldKill> held)
    {
        var ledger = new VerdictLedger();
        var streak = new AloneStreak();
        var read = 0;
        foreach (var h in held)
        {
            read++;
            ledger.Record(h.M.Id, MutantStatus.Killed, killedBy: "T.A");
            if (streak.Read(confirmed: true, exempt: false))
            {
                break;
            }
        }

        var untaken = held.Skip(read).Select(h => h.M.Id).ToHashSet();
        Rechecks.LeaveUnconfirmed(held, untaken, ledger);
        return ledger;
    }

    private string Source()
    {
        var src = Path.Combine(dir, "Calc.cs");
        File.WriteAllText(src, "class Calc { int Add(int a, int b) => a + b; }\n");
        return src;
    }

    /// <summary>Seven held kills, five of them confirmed before the pass stopped, beside one survivor.</summary>
    private (RunOutcome Outcome, List<Mutant> Catalog) StoppedRun()
    {
        var src = Source();
        var catalog = Enumerable.Range(1, 8).Select(i => M(i, src)).ToList();
        var ledger = AfterAlonePass(catalog.Take(7).Select(Held).ToList());
        ledger.Record(8, MutantStatus.Survived);
        return (ledger.Snapshot(catalog), catalog);
    }

    [Test]
    public async Task A_held_kill_the_streak_stop_left_unread_is_unconfirmed_and_not_killed()
    {
        var (o, _) = StoppedRun();

        await Assert.That((o.Killed, o.Unconfirmed, o.Survived, o.Pending)).IsEqualTo((5, 2, 1, 0));
        await Assert.That(o.UnconfirmedKills.Select(m => m.Id)).IsEquivalentTo([6, 7]);
        await Assert.That(o.Score).IsEqualTo(100.0 * 5 / 6);
        await Assert.That(o.Survivors.Select(m => m.Id)).IsEquivalentTo([8]);
        // What the sweep saw of it is kept, for the reports.
        await Assert.That(o.Verdicts[7].Reason).IsEqualTo("warm lane: cooperative timeout");
    }

    [Test]
    public async Task An_unconfirmed_data_table_kill_pins_nothing()
    {
        var ledger = new VerdictLedger();
        ledger.Record(1, MutantStatus.Killed);
        ledger.Record(2, Held(M(2)).Killed with { Unconfirmed = true });
        var o = ledger.Snapshot([M(1, isData: true), M(2, isData: true)]);

        await Assert.That((o.DataKilled, o.DataDenom, o.Unconfirmed)).IsEqualTo((1, 1, 0));
    }

    [Test]
    public async Task The_json_report_lists_it_as_ignored_with_its_reason()
    {
        var (o, _) = StoppedRun();
        var byId = JsonNode.Parse(ReportSchema.BuildReport(o))!["files"]!.AsObject()
            .SelectMany(f => f.Value!["mutants"]!.AsArray())
            .ToDictionary(m => m!["id"]!.GetValue<string>(), m => m!);

        await Assert.That(byId["5"]["status"]!.GetValue<string>()).IsEqualTo("Killed");
        await Assert.That(byId["6"]["status"]!.GetValue<string>()).IsEqualTo("Ignored");
        await Assert.That(byId["6"]["statusReason"]!.GetValue<string>()).IsEqualTo(
            $"unconfirmed: Killed; {RunOutcome.UnconfirmedReason}; warm lane: cooperative timeout");

        // A Stryker-schema viewer scores the run as the console does.
        var statuses = byId.Values.Select(m => m["status"]!.GetValue<string>()).ToList();
        var detected = statuses.Count(s => s == "Killed");
        var valid = detected + statuses.Count(s => s is "Survived" or "NoCoverage");
        await Assert.That(100.0 * detected / valid).IsEqualTo(o.Score);
    }

    [Test]
    public async Task The_html_report_counts_and_marks_it_apart()
    {
        var (o, _) = StoppedRun();
        var html = HtmlReport.Render(o, "Calc.dll", TimeProvider.System);
        const string marker = "window.REPORT=";
        var start = html.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var report = JsonNode.Parse(html[start..html.IndexOf(";</script>", start, StringComparison.Ordinal)])!;

        await Assert.That(report["totals"]!["killed"]!.GetValue<int>()).IsEqualTo(5);
        await Assert.That(report["totals"]!["unconfirmed"]!.GetValue<int>()).IsEqualTo(2);
        var marked = report["files"]!.AsArray().SelectMany(f => f!["mutants"]!.AsArray())
            .Where(m => m!["unconfirmed"]?.GetValue<bool>() == true)
            .Select(m => m!["id"]!.GetValue<int>());
        await Assert.That(marked).IsEquivalentTo([6, 7]);
    }

    [Test]
    public async Task The_note_counts_an_unstable_test_only_for_the_kills_it_counts()
    {
        // A data mutant is in no count, so its unstable test mustn't take the blame for the other kill.
        var catalog = new List<Mutant> { M(1), M(2, isData: true), M(3) };
        var ledger = new VerdictLedger();
        var kill = new Verdict(MutantStatus.Killed, 0, null, KilledBy: "T.A", Unconfirmed: true);
        ledger.Record(1, kill);
        ledger.Record(2, kill with { Unstable = true });
        ledger.Record(3, MutantStatus.Survived);
        var o = ledger.Snapshot(catalog);
        await Assert.That((o.Unconfirmed, o.UnconfirmedByUnstable)).IsEqualTo((1, 0));

        ledger.Record(3, kill with { Unstable = true });
        o = ledger.Snapshot(catalog);
        await Assert.That((o.Unconfirmed, o.UnconfirmedByUnstable)).IsEqualTo((2, 1));
    }

    [Test]
    public async Task The_results_file_lists_it_as_untrusted()
    {
        var (o, catalog) = StoppedRun();
        var results = RunResults.From(o, catalog, dir, new Dictionary<int, string[]>(),
            new Dictionary<string, double>(), ReportTests.None, [], null, "Calc.dll", 0, aborted: false);

        await Assert.That((results.Totals.Killed, results.Totals.Unconfirmed, results.Totals.Pending))
            .IsEqualTo((5, 2, 0));
        var untrusted = results.Mutants.Where(m => RunQueries.GroupOf(m) == RunQueries.Groups.Untrusted).ToList();
        await Assert.That(untrusted.Count).IsEqualTo(2);
        await Assert.That(untrusted.Select(m => m.TrustNote).Distinct()).IsEquivalentTo([RunOutcome.UnconfirmedReason]);
    }

    [Test]
    public async Task The_console_listing_tags_it_unconfirmed()
    {
        var (o, _) = StoppedRun();
        var listing = MutantPresenter.RenderReport(o.UnconfirmedKills.ToList(), o);

        await Assert.That(listing).Contains("[unconfirmed kill]");
        await Assert.That(listing).DoesNotContain("[killed]");
    }

    [Test]
    public async Task The_run_history_keeps_nothing_of_it()
    {
        var (o, catalog) = StoppedRun();
        var history = new LoadedHistory(
            "",
            new RunHistory(),
            catalog.ToDictionary(m => m.Id, m => (ulong)m.Id),
            [],
            "");
        var observed = HistoryReuse.ObserveVerdicts(history, catalog, o, new TestNames(new Dictionary<string, string>()),
            new Dictionary<int, HistoryRoute>(), _ => 0, new Dictionary<int, byte>(), new HashSet<int>(), _ => null,
            new HashSet<int>(), _ => 0, new HashSet<int>());

        // Six would otherwise be a hang a later run could reuse.
        await Assert.That(observed.Keys.Order()).IsEquivalentTo([1UL, 2UL, 3UL, 4UL, 5UL, 8UL]);

        // An earlier flip outlives it: forgetting one would let a later run reuse an unsteady verdict.
        var source = new HistorySource("c", "e", "h", 1);
        var before = new RunHistory().Next(new Dictionary<ulong, HistoryEntry>
        {
            [6] = new(HistoryVerdict.Survived, Flips: 1),
        }, source, 20_000);
        var next = before.Next(observed.ToDictionary(kv => kv.Key, kv => kv.Value.Entry), source, 20_001);
        await Assert.That(next.Entries[6]).IsEqualTo(before.Entries[6]);
    }

    [Test]
    public async Task A_recheck_left_unconfirmed_is_not_said_to_agree()
    {
        await Assert.That(new ReuseSummary(9, 0, 3, 0).RecheckOutcome).IsEqualTo("all agreed with the history");
        await Assert.That(new ReuseSummary(9, 0, 2, 0, Undecided: 1).RecheckOutcome)
            .IsEqualTo("2 agreed with the history; 1 reached no verdict to compare");
        await Assert.That(new ReuseSummary(9, 0, 0, 0, Undecided: 1).RecheckOutcome)
            .IsEqualTo("none reached a verdict to compare");
        await Assert.That(new ReuseSummary(9, 0, 2, 1, Undecided: 1).RecheckOutcome).DoesNotContain("agreed with");
    }

    [Test]
    public async Task Another_suites_kill_settles_it_and_its_survivor_does_not()
    {
        var unconfirmed = Held(M(1)).Killed with { Unconfirmed = true };
        var kill = new Verdict(MutantStatus.Killed, 0, null, "T.Pins");
        var survived = new Verdict(MutantStatus.Survived, 0, null);

        // A later suite still runs it, so its kill can stand in for the unconfirmed one.
        await Assert.That(SuiteVerdicts.IsStandingKill(unconfirmed)).IsFalse();
        await Assert.That(SuiteVerdicts.IsStandingKill(kill)).IsTrue();
        await Assert.That(SuiteVerdicts.Merge([("A", unconfirmed), ("B", kill)], named: true).KilledBy)
            .IsEqualTo("B: T.Pins");
        await Assert.That(SuiteVerdicts.Merge([("A", unconfirmed), ("B", survived)], named: true).Unconfirmed).IsTrue();
        await Assert.That(SuiteVerdicts.Merge([("A", survived), ("B", unconfirmed)], named: true).Unconfirmed).IsTrue();
    }

    [Test]
    public async Task A_run_of_only_unconfirmed_kills_fails_a_break_and_shows_no_score()
    {
        var ledger = new VerdictLedger();
        ledger.Record(1, Held(M(1)).Killed with { Unconfirmed = true });
        var o = ledger.Snapshot([M(1)]);

        await Assert.That(RunReport.ExitCode(o, aborted: false, thresholdBreak: 60)).IsEqualTo(ExitCodes.BelowBreak);
        await Assert.That(RunReport.ExitCode(o, aborted: false, thresholdBreak: null)).IsEqualTo(ExitCodes.Completed);
        await Assert.That(RunOutcome.NoVerifiedScore(0, 1)).IsEqualTo("no verified score: all 1 kill is unconfirmed");
        await Assert.That(RunOutcome.NoVerifiedScore(2, 1)).Contains("2 unverified survivors and 1 unconfirmed kill");
    }

    [Test]
    public async Task The_gui_feed_counts_it_apart_from_pending()
    {
        using var ms = new MemoryStream();
        await using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            GuiRunUi.WriteSummary(w, SummaryOf(StoppedRun().Outcome));
            w.WriteEndObject();
        }
        var summary = JsonNode.Parse(ms.ToArray())!;

        await Assert.That(summary["unconfirmed"]!.GetValue<int>()).IsEqualTo(2);
        await Assert.That(summary["pending"]!.GetValue<int>()).IsEqualTo(0);
    }

    [Test]
    public async Task The_console_summary_counts_it_beside_the_kills_and_says_why()
    {
        var lines = SummaryRenderer.Render(SummaryOf(StoppedRun().Outcome), color: false).ToList();

        await Assert.That(lines).Contains(l => l.Contains("◌ unconfirmed   2", StringComparison.Ordinal));
        await Assert.That(lines).Contains(l => l.Contains(
            "2 kills left unconfirmed by the alone pass (stopped after 5 confirmed)", StringComparison.Ordinal));
        await Assert.That(lines[0]).Contains("83.3%");
        // Bars line up with the rows around them.
        int Bar(string label) => lines.First(l => l.Contains(label, StringComparison.Ordinal)).IndexOf('█');

        await Assert.That(Bar("◌ unconfirmed")).IsEqualTo(Bar("✓ killed"));

        var none = SummaryRenderer.Render(SummaryOf(StoppedRun().Outcome) with { Unconfirmed = 0 }, color: false);
        await Assert.That(none).DoesNotContain(l => l.Contains("unconfirmed", StringComparison.Ordinal));
    }

    private static RunSummary SummaryOf(RunOutcome o) => new(
        Scored: o.Scored, Killed: o.Killed, TimeoutCoop: 0, TimeoutHard: 0, Survived: o.Survived,
        NoCoverage: o.NoCoverage, Score: o.Score, ThresholdBreak: null, ThresholdHigh: null,
        Workers: 4, Respawns: 0, WarmCovered: 8, MsPerMutant: 10, Cold: 0,
        BuildS: 1, CoverageS: 1, WarmS: 1, ColdS: 0, TotalS: 3, HardUnguarded: 0, HardGuarded: 0,
        DataKilled: 0, DataDenom: 0, AuditS: 0, AuditSampled: 0, AuditDiverged: 0, AuditFlaky: 0,
        SuiteIdempotent: null, FirstTouchFound: 0, FirstTouchRerouted: 0,
        CandidatesCollected: 0, CandidatesKept: 0, CandidateFilesReverted: 0, HtmlPath: null,
        Unverified: o.Unverified, Unconfirmed: o.Unconfirmed);
}
