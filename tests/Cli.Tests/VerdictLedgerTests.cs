using System.Text.Json.Nodes;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The verdict ledger (arch #3): verdicts live in one module, keyed by mutant id, and the
/// score is a pure function of (catalog, verdicts). Before the ledger existed this arithmetic
/// was only reachable through a full build + sweep (~420s of E2E fixture per data point);
/// these are the in-process tests that split out. KnownVerdictsTests in Engine.Tests remains
/// the end-to-end net proving the phases actually feed the ledger.
/// </summary>
public class VerdictLedgerTests
{
    private static Mutant M(int id, bool isData = false, string? file = null) => new()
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
            : new SourceInfo(file, 1, 20, 1, 25, "class Calc { int Add(int a, int b) => a + b; }"),
    };

    [Test]
    public async Task Snapshot_counts_killed_survived_nocoverage_and_scores()
    {
        var catalog = new[] { M(1), M(2), M(3), M(4), M(5) };
        var ledger = new VerdictLedger();
        ledger.Record(1, MutantStatus.Killed, 12);
        ledger.Record(2, MutantStatus.Killed, 8);
        ledger.Record(3, MutantStatus.Survived, 7);
        ledger.Record(4, MutantStatus.NoCoverage);
        // 5 never recorded -> Pending

        var o = ledger.Snapshot(catalog);
        await Assert.That(o.Scored).IsEqualTo(5);
        await Assert.That(o.Killed).IsEqualTo(2);
        await Assert.That(o.Survived).IsEqualTo(1);
        await Assert.That(o.NoCoverage).IsEqualTo(1);
        await Assert.That(o.Pending).IsEqualTo(1);
        // Score is killed over (killed + survived + no-coverage) — pending stays out.
        await Assert.That(o.Score).IsEqualTo(100.0 * 2 / 4);
        await Assert.That(o.Of(catalog[0]).Millis).IsEqualTo(12);
    }

    [Test]
    public async Task Zero_denominator_is_a_zero_score_not_a_NaN()
    {
        var catalog = new[] { M(1), M(2) };
        var ledger = new VerdictLedger();
        ledger.Record(1, MutantStatus.NoCoverage);

        var o = ledger.Snapshot(catalog);
        await Assert.That(o.Score).IsEqualTo(0);

        await Assert.That(RunOutcome.Empty.Score).IsEqualTo(0);
        await Assert.That(RunOutcome.Empty.Scored).IsEqualTo(0);
    }

    [Test]
    public async Task Data_mutants_are_counted_separately_and_never_survive_the_score()
    {
        // One data survivor and one data kill around a real killed/survived pair: the data
        // rows must move DataKilled/DataDenom only (--data-detail scores "data coverage",
        // not adequacy), and the data survivor must stay out of the survivors list.
        var catalog = new[] { M(1), M(2), M(3, isData: true), M(4, isData: true), M(5, isData: true) };
        var ledger = new VerdictLedger();
        ledger.Record(1, MutantStatus.Killed);
        ledger.Record(2, MutantStatus.Survived);
        ledger.Record(3, MutantStatus.Killed);
        ledger.Record(4, MutantStatus.Survived);
        // 5 (data) never ran -> in neither data counter

        var o = ledger.Snapshot(catalog);
        await Assert.That(o.Scored).IsEqualTo(2);
        await Assert.That(o.Killed).IsEqualTo(1);
        await Assert.That(o.Survived).IsEqualTo(1);
        await Assert.That(o.Score).IsEqualTo(50.0);
        await Assert.That(o.DataKilled).IsEqualTo(1);
        await Assert.That(o.DataDenom).IsEqualTo(2);
        await Assert.That(o.Survivors.Select(m => m.Id)).IsEquivalentTo([2]);
    }

    [Test]
    public async Task Concurrent_lanes_recording_produce_a_deterministic_snapshot()
    {
        // Disjoint ids across 8 "lanes", exactly like warm lanes draining one queue: whatever
        // the interleaving, the snapshot must land on the same counts every time.
        var catalog = Enumerable.Range(1, 800).Select(i => M(i)).ToList();
        var ledger = new VerdictLedger();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(lane => Task.Run(() =>
        {
            for (int id = lane + 1; id <= 800; id += 8)
            {
                ledger.Record(id, id % 2 == 0 ? MutantStatus.Killed : MutantStatus.Survived, id);
            }
        })));

        var o = ledger.Snapshot(catalog);
        await Assert.That(o.Killed).IsEqualTo(400);
        await Assert.That(o.Survived).IsEqualTo(400);
        await Assert.That(o.Pending).IsEqualTo(0);
        await Assert.That(o.Score).IsEqualTo(50.0);
    }

    [Test]
    public async Task Audit_compare_diffs_two_ledgers_and_never_touches_the_run()
    {
        var sample = new[] { M(1), M(2), M(3), M(4), M(5) };
        var run = new VerdictLedger();
        run.Record(1, MutantStatus.Killed, 5);
        run.Record(2, MutantStatus.Survived, 5);
        run.Record(3, MutantStatus.Killed, 5, "cooperative timeout"); // inferred, not observed
        run.Record(4, MutantStatus.Killed, 5);
        run.Record(5, MutantStatus.Pending, 5); // a hard kill held for a reading alone after the audit

        var audit = new VerdictLedger();
        audit.Record(1, MutantStatus.Killed); // agrees
        audit.Record(2, MutantStatus.Killed); // observed flip -> isolation evidence
        audit.Record(3, MutantStatus.Survived); // flip on an inferred verdict -> timing note only
        // 4: the audit pass never decided it (abort) -> absence of a verdict is not a disagreement
        audit.Record(5, MutantStatus.Killed); // nor is the first pass's, not decided yet

        var result = IsolationAudit.Compare(sample, run, audit);
        await Assert.That(result.Sampled).IsEqualTo(5);
        await Assert.That(result.Divergences.Select(d => d.Mutant.Id)).IsEquivalentTo([2]);
        await Assert.That(result.Divergences[0].First).IsEqualTo(MutantStatus.Survived);
        await Assert.That(result.Divergences[0].Second).IsEqualTo(MutantStatus.Killed);
        await Assert.That(result.Flaky.Select(d => d.Mutant.Id)).IsEquivalentTo([3]);
        await Assert.That(result.Flaky[0].InferredReason).IsEqualTo("cooperative timeout");
        await Assert.That(result.Clean).IsFalse();

        // No rollback to get wrong anymore: the run's ledger still answers with the first
        // pass's verdicts because the audit never wrote to it.
        await Assert.That(run.StatusOf(2)).IsEqualTo(MutantStatus.Survived);
        await Assert.That(run[2].Millis).IsEqualTo(5);
    }

    [Test]
    public async Task Stryker_json_reports_the_same_verdicts_as_the_outcome()
    {
        // Sink parity: the JSON artifact is generated from the same RunOutcome the summary
        // renders, so its per-mutant statuses must aggregate to exactly the outcome's counts
        // (data mutants surface as Ignored, mirroring their exclusion from the score).
        var dir = Directory.CreateTempSubdirectory("verdict-ledger-sink-parity");
        try
        {
            var src = Path.Combine(dir.FullName, "Calc.cs");
            await File.WriteAllTextAsync(src, "class Calc { int Add(int a, int b) => a + b; }\n");
            var catalog = new[] { M(1, file: src), M(2, file: src), M(3, file: src), M(4, isData: true, file: src) };
            var ledger = new VerdictLedger();
            ledger.Record(1, MutantStatus.Killed, 12);
            ledger.Record(2, MutantStatus.Survived, 7);
            ledger.Record(3, MutantStatus.NoCoverage);
            ledger.Record(4, MutantStatus.Survived);
            var outcome = ledger.Snapshot(catalog);

            var json = JsonNode.Parse(ReportSchema.BuildReport(outcome))!;
            var statuses = json["files"]!.AsObject()
                .SelectMany(f => f.Value!["mutants"]!.AsArray())
                .Select(m => m!["status"]!.GetValue<string>())
                .ToList();

            await Assert.That(statuses.Count(s => s == "Killed")).IsEqualTo(outcome.Killed);
            await Assert.That(statuses.Count(s => s == "Survived")).IsEqualTo(outcome.Survived);
            await Assert.That(statuses.Count(s => s == "NoCoverage")).IsEqualTo(outcome.NoCoverage);
            await Assert.That(statuses.Count(s => s == "Ignored")).IsEqualTo(1);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Stryker_json_scores_the_same_as_the_console_with_unverified_survivors()
    {
        // A Stryker-schema reader (the dashboard, mutation-testing-elements) must not score unverified first-touch
        // survivors. Score the JSON the way the elements metrics do and it must match the outcome, on both of its scores.
        var dir = Directory.CreateTempSubdirectory("verdict-ledger-json-score");
        try
        {
            var src = Path.Combine(dir.FullName, "Calc.cs");
            await File.WriteAllTextAsync(src, "class Calc { int Add(int a, int b) => a + b; }\n");
            var catalog = Enumerable.Range(1, 9).Select(i => M(i, isData: i == 9, file: src)).ToArray();
            var ledger = new VerdictLedger();
            ledger.Record(1, MutantStatus.Killed, killedBy: "T.A");
            ledger.Record(2, MutantStatus.Killed, killedBy: "T.A");
            ledger.Record(3, MutantStatus.Killed, killedBy: "T.A"); // first touch, but a kill stands
            ledger.Record(4, MutantStatus.Survived);
            ledger.Record(5, MutantStatus.Survived); // unverified
            ledger.Record(6, MutantStatus.Survived); // unverified
            ledger.Record(7, MutantStatus.NoCoverage);
            ledger.Record(8, MutantStatus.Survived); // unverified
            ledger.Record(9, MutantStatus.Survived); // data
            var outcome = ledger.Snapshot(catalog, new HashSet<int> { 3, 5, 6, 8 });
            await Assert.That(outcome.Unverified).IsEqualTo(3);

            var statuses = JsonNode.Parse(ReportSchema.BuildReport(outcome))!["files"]!.AsObject()
                .SelectMany(f => f.Value!["mutants"]!.AsArray())
                .Select(m => m!["status"]!.GetValue<string>())
                .ToList();

            // mutation-testing-elements calculateMetrics: detected = Killed + Timeout;
            // valid = detected + Survived + NoCoverage; Ignored, Pending, CompileError and RuntimeError stay out.
            int detected = statuses.Count(s => s is "Killed" or "Timeout");
            int valid = detected + statuses.Count(s => s is "Survived" or "NoCoverage");
            await Assert.That(100.0 * detected / valid).IsEqualTo(outcome.Score);
            await Assert.That(statuses.Count(s => s == "Ignored")).IsEqualTo(outcome.Unverified + 1);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Stryker_json_traces_each_kill_to_its_test_and_reason()
    {
        // A disputed kill must be traceable from the report alone — killedBy in the same
        // id space as coveredBy (so the viewer links them), and statusReason saying why.
        var dir = Directory.CreateTempSubdirectory("verdict-ledger-killed-by");
        try
        {
            var src = Path.Combine(dir.FullName, "Calc.cs");
            await File.WriteAllTextAsync(src, "class Calc { int Add(int a, int b) => a + b; }\n");
            var catalog = new[] { M(1, file: src), M(2, file: src), M(3, file: src), M(4, isData: true, file: src) };
            var ledger = new VerdictLedger();
            ledger.Record(1, MutantStatus.Killed, 12, killedBy: "T.Worlds",
                reason: "warm lane: T.Worlds — Too many concurrent Worlds");
            ledger.Record(2, MutantStatus.Killed, 30, "cooperative timeout",
                reason: "warm lane: cooperative timeout — exceeded its 250 ms budget");
            ledger.Record(3, MutantStatus.Survived);
            ledger.Record(4, MutantStatus.Killed, killedBy: "T.Data", reason: "warm lane: T.Data — boom");

            var json = JsonNode.Parse(ReportSchema.BuildReport(ledger.Snapshot(catalog)))!;
            var byId = json["files"]!.AsObject()
                .SelectMany(f => f.Value!["mutants"]!.AsArray())
                .ToDictionary(m => m!["id"]!.GetValue<string>(), m => m!);

            await Assert.That(byId["1"]["killedBy"]!.AsArray().Select(t => t!.GetValue<string>()))
                .IsEquivalentTo(["T.Worlds"]);
            await Assert.That(byId["1"]["statusReason"]!.GetValue<string>())
                .IsEqualTo("warm lane: T.Worlds — Too many concurrent Worlds");
            // A timeout has no test to blame, only the budget it overran.
            await Assert.That(byId["2"]["killedBy"]).IsNull();
            await Assert.That(byId["2"]["statusReason"]!.GetValue<string>())
                .IsEqualTo("warm lane: cooperative timeout — exceeded its 250 ms budget");
            await Assert.That(byId["3"]["killedBy"]).IsNull();
            await Assert.That(byId["3"]["statusReason"]).IsNull();
            // A data mutant keeps its data-coverage marker, and gains the reason after it.
            await Assert.That(byId["4"]["killedBy"]!.AsArray().Count).IsEqualTo(1);
            await Assert.That(byId["4"]["statusReason"]!.GetValue<string>())
                .IsEqualTo("data-coverage: Killed; warm lane: T.Data — boom");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Disabled_mutants_are_listed_as_ignored_and_counted_nowhere()
    {
        // A disable comment took the mutant out at build time: never run, so in no count or score, but both reports
        // list it, with the comment's reason.
        var dir = Directory.CreateTempSubdirectory("verdict-ledger-disabled");
        try
        {
            var src = Path.Combine(dir.FullName, "Calc.cs");
            await File.WriteAllTextAsync(src, "class Calc { int Add(int a, int b) => a + b; }\n");
            var ledger = new VerdictLedger();
            ledger.Record(1, MutantStatus.Killed, killedBy: "T.A");
            var disabled = new Mutant
            {
                Id = 2,
                DeclaringType = "Calc",
                MethodName = "Add",
                Operator = "Arithmetic",
                Symbol = "+  ->  *",
                Replacement = "a * b",
                Disabled = "pool sizing: perf only",
                Source = new SourceInfo(src, 1, 39, 1, 44, "class Calc { int Add(int a, int b) => a + b; }"),
            };
            var outcome = ledger.Snapshot([M(1, file: src)]) with { Disabled = [disabled] };

            await Assert.That(outcome.Scored).IsEqualTo(1);
            await Assert.That(outcome.Pending).IsEqualTo(0);
            await Assert.That(outcome.Score).IsEqualTo(100);

            var json = JsonNode.Parse(ReportSchema.BuildReport(outcome))!;
            var byId = json["files"]!.AsObject()
                .SelectMany(f => f.Value!["mutants"]!.AsArray())
                .ToDictionary(m => m!["id"]!.GetValue<string>(), m => m!);
            await Assert.That(byId["2"]["status"]!.GetValue<string>()).IsEqualTo("Ignored");
            await Assert.That(byId["2"]["statusReason"]!.GetValue<string>()).IsEqualTo("pool sizing: perf only");
            await Assert.That(byId["1"]["status"]!.GetValue<string>()).IsEqualTo("Killed");

            var html = HtmlReport.Render(outcome, "Calc", TimeProvider.System);
            int start = html.IndexOf("window.REPORT=", StringComparison.Ordinal) + "window.REPORT=".Length;
            int end = html.IndexOf(";</script>", start, StringComparison.Ordinal);
            var htmlById = JsonNode.Parse(html[start..end])!["files"]!.AsArray()
                .SelectMany(f => f!["mutants"]!.AsArray())
                .ToDictionary(m => m!["id"]!.GetValue<int>(), m => m!);
            await Assert.That(htmlById[2]["ignored"]!.GetValue<string>()).IsEqualTo("pool sizing: perf only");
            await Assert.That(htmlById[1]["ignored"]).IsNull();
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task First_touch_mutants_left_warm_are_marked_in_both_reports()
    {
        // A run that says "N left in warm lanes … verdicts NOT reproducible" marks them, so a
        // reader can tell which survivors to distrust. The caveat leads
        // the statusReason (it qualifies everything after it); the HTML carries a flag for its badge.
        var dir = Directory.CreateTempSubdirectory("verdict-ledger-first-touch");
        try
        {
            var src = Path.Combine(dir.FullName, "Calc.cs");
            await File.WriteAllTextAsync(src, "class Calc { int Add(int a, int b) => a + b; }\n");
            var catalog = new[] { M(1, file: src), M(2, file: src), M(3, file: src) };
            var ledger = new VerdictLedger();
            ledger.Record(1, MutantStatus.Survived, reason: "warm lane: all 3 covering test(s) passed");
            ledger.Record(2, MutantStatus.Survived);
            ledger.Record(3, MutantStatus.Killed, killedBy: "T.A", reason: "warm lane: T.A — boom");
            var outcome = ledger.Snapshot(catalog, new HashSet<int> { 1, 2 });

            // The two survivors are not verified, so they leave the survivor count and the score; the kill stays.
            await Assert.That(outcome.Survived).IsEqualTo(0);
            await Assert.That(outcome.Unverified).IsEqualTo(2);
            await Assert.That(outcome.Killed).IsEqualTo(1);
            await Assert.That(outcome.Score).IsEqualTo(100);
            await Assert.That(outcome.Survivors).IsEmpty();
            await Assert.That(outcome.UnverifiedSurvivors.Select(m => m.Id)).IsEquivalentTo([1, 2]);

            var json = JsonNode.Parse(ReportSchema.BuildReport(outcome))!;
            var byId = json["files"]!.AsObject()
                .SelectMany(f => f.Value!["mutants"]!.AsArray())
                .ToDictionary(m => m!["id"]!.GetValue<string>(), m => m!);
            // Ignored, so a Stryker-schema reader leaves them out of its score as the console does; the verdict
            // they would have had leads the statusReason, as a data mutant's does.
            await Assert.That(byId["1"]["status"]!.GetValue<string>()).IsEqualTo("Ignored");
            await Assert.That(byId["1"]["statusReason"]!.GetValue<string>())
                .IsEqualTo("unverified: Survived; " + RunOutcome.FirstTouchLeftWarmReason
                    + "; warm lane: all 3 covering test(s) passed");
            await Assert.That(byId["2"]["status"]!.GetValue<string>()).IsEqualTo("Ignored");
            await Assert.That(byId["2"]["statusReason"]!.GetValue<string>())
                .IsEqualTo("unverified: Survived; " + RunOutcome.FirstTouchLeftWarmReason);
            await Assert.That(byId["3"]["status"]!.GetValue<string>()).IsEqualTo("Killed");
            await Assert.That(byId["3"]["statusReason"]!.GetValue<string>()).IsEqualTo("warm lane: T.A — boom");
            await Assert.That(RunOutcome.FirstTouchLeftWarmReason).Contains("may not reproduce");

            var html = HtmlReport.Render(outcome, "Calc", TimeProvider.System);
            int start = html.IndexOf("window.REPORT=", StringComparison.Ordinal) + "window.REPORT=".Length;
            int end = html.IndexOf(";</script>", start, StringComparison.Ordinal);
            var payload = JsonNode.Parse(html[start..end])!;
            var htmlById = payload["files"]!.AsArray()
                .SelectMany(f => f!["mutants"]!.AsArray())
                .ToDictionary(m => m!["id"]!.GetValue<int>(), m => m!);
            await Assert.That(htmlById[1]["firstTouch"]!.GetValue<bool>()).IsTrue();
            await Assert.That(htmlById[2]["firstTouch"]!.GetValue<bool>()).IsTrue();
            await Assert.That(htmlById[3]["firstTouch"]).IsNull();
            await Assert.That(payload["totals"]!["survived"]!.GetValue<int>()).IsEqualTo(0);
            await Assert.That(payload["totals"]!["unverified"]!.GetValue<int>()).IsEqualTo(2);
            // The badge text the app shows, and its explanation, ship in the app itself.
            await Assert.That(html).Contains("first touch");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
