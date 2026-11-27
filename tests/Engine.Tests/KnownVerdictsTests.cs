using System.Text;
using System.Text.Json.Nodes;

namespace Engine.Tests;

/// <summary>
/// Invariant B — known verdicts. The KnownVerdicts fixture forces the fate of every
/// mutation point (see its Verdicts.cs); a full `mutato` run must reproduce exactly
/// the checked-in expectation: same mutants by (file, line, mutator, replacement)
/// AND the same per-mutant status. Verdict drift (an operator change, a schemata
/// behaviour change, a runner-fidelity bug flipping Survived/Killed) becomes a
/// visible expectation-file diff instead of silent corruption.
///
/// To update after an INTENTIONAL operator change:
///   UPDATE_EXPECTED_MUTANTS=1 dotnet run --project tests/Engine.Tests \
///     --treenode-filter "/*/*/KnownVerdictsTests/*"
/// then review the tests/fixtures/KnownVerdicts/expected-mutants.tsv diff in the PR.
/// </summary>
[NotInParallel("fixture:KnownVerdicts")]
public class KnownVerdictsTests
{
    [Test]
    public async Task Full_run_reproduces_every_forced_verdict()
    {
        Harness.CleanFixture("KnownVerdicts");
        var scratch = Harness.ScratchDir("known-verdicts");
        var report = Path.Combine(scratch, "report.json");
        var fx = Harness.Fixture("KnownVerdicts");

        // Pose as a GitHub Actions job (see the job-summary assertion at the end). mutato's own
        // output is unaffected: it reads CI, not GITHUB_ACTIONS, and the harness forces --plain.
        var stepSummary = Path.Combine(scratch, "gh-step-summary.md");
        File.WriteAllText(stepSummary, "");
        var aggregateDir = Path.Combine(scratch, "tunit-aggregate");
        Directory.CreateDirectory(aggregateDir);
        var verdictLog = Path.Combine(scratch, "verdicts.log");
        var env = new Dictionary<string, string>
        {
            // Per-mutant kind (res / coop-timeout / hard-kill / under-ran) for the failure
            // message — see VerdictRowsFor.
            ["MUTATO_VERDICT_LOG"] = verdictLog,
            ["GITHUB_ACTIONS"] = "true",
            ["GITHUB_STEP_SUMMARY"] = stepSummary,
            // As engine-tests.yml sets it job-wide, so the spawned hosts see what CI gives them.
            ["TUNIT_AGGREGATE_DIR"] = aggregateDir,
            ["TUNIT_AGGREGATE_REPORTS"] = "defer",
        };

        var r = Harness.Mutate("KnownVerdicts", env,
            "--project", Path.Combine(fx, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--tests-project", Path.Combine(fx, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(File.Exists(report))
            .IsTrue()
            .Because("mutato produced no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);

        var actual = Harness.ParseReport(report);
        var expectedFile = Path.Combine(fx, "expected-mutants.tsv");
        if (Environment.GetEnvironmentVariable("UPDATE_EXPECTED_MUTANTS") == "1")
        {
            File.WriteAllText(expectedFile,
                "# KnownVerdicts expectation — one mutant per line: file<TAB>line<TAB>mutator<TAB>replacement<TAB>status\n" +
                "# Regenerate ONLY for an intentional operator/verdict change:\n" +
                "#   UPDATE_EXPECTED_MUTANTS=1 dotnet run --project tests/Engine.Tests --treenode-filter \"/*/*/KnownVerdictsTests/*\"\n" +
                "# then audit the diff against the forced verdicts documented in KnownVerdicts/Verdicts.cs.\n" +
                Harness.RenderRows(actual));
        }

        var expected = Harness.ParseRows(File.ReadAllText(expectedFile));
        await AssertSameVerdicts(expected, actual, r, verdictLog);

        // Piggybacked (#467): every kill is traceable from the report. Each Killed mutant says why,
        // and a test named in killedBy is one of the mutant's own covering tests, in the same id
        // space coveredBy uses — the viewer links the two by id.
        var nodes = Harness.ReportMutantNodes(report);
        var killed = nodes.Where(m => m["status"]!.GetValue<string>() == "Killed").ToList();
        await Assert.That(killed.Where(m => m["statusReason"] is null).Select(m => m.ToJsonString()))
            .IsEmpty();
        var traced = killed.Where(m => m["killedBy"] is not null).ToList();
        await Assert.That(traced).IsNotEmpty().Because("no kill named the test that scored it");
        foreach (var m in traced)
        {
            var by = m["killedBy"]!.AsArray().Select(t => t!.GetValue<string>()).ToList();
            var cov = m["coveredBy"]?.AsArray().Select(t => t!.GetValue<string>()).ToHashSet() ?? [];
            await Assert.That(by.All(cov.Contains)).IsTrue().Because(m.ToJsonString());
        }

        // Piggybacked (#646): testFiles names each test the mutants refer to, once, by its class and method — with
        // none of the digit-only segments a TUnit id carries.
        var testFiles = JsonNode.Parse(File.ReadAllText(report))!["testFiles"]!.AsObject();
        var named = testFiles.SelectMany(f => f.Value!["tests"]!.AsArray())
            .ToDictionary(t => t!["id"]!.GetValue<string>(), t => t!["name"]!.GetValue<string>());
        var referred = nodes.SelectMany(m => (m["killedBy"]?.AsArray() ?? []).Concat(m["coveredBy"]?.AsArray() ?? []))
            .Select(t => t!.GetValue<string>()).ToHashSet();
        await Assert.That(referred.Where(id => !named.ContainsKey(id))).IsEmpty();
        await Assert.That(named.Values.Where(n => !n.StartsWith(
            "KnownVerdicts.Tests.VerdictsTests.",
            StringComparison.Ordinal)
            || n.Split('.').Any(seg => seg.All(char.IsDigit)))).IsEmpty();

        // Survivors exist by design; with no break threshold a completed run exits 0 (#394).
        await Assert
            .That(expected.Any(m => m.Status == "Survived"))
            .IsTrue()
            .Because("expectation file lost its survivors — fixture degenerate");
        await Assert.That(r.ExitCode).IsEqualTo(0);

        // Piggybacked: no test host may write to the GitHub Actions job summary. TUnit's
        // GitHubReporter appends a section per run and this fixture kills mutants by design, so
        // an unscrubbed GITHUB_STEP_SUMMARY turns a green job into a wall of red "❌ 1 failed"
        // — the mutants doing their job, misread as a broken build. See TestHostEnv.Scrub.
        var summaryText = File.ReadAllText(stepSummary);
        await Assert.That(summaryText).IsEmpty().Because(
            "a test host wrote to $GITHUB_STEP_SUMMARY:\n" + summaryText);

        // Same again for the report aggregate: a sidecar dropped here by a spawned host is a
        // fixture suite (killed mutants and all) folded into CI's merged HTML report.
        var sidecars = Directory.GetFiles(aggregateDir, "*.tunit-report.json", SearchOption.AllDirectories);
        await Assert.That(sidecars).IsEmpty().Because(
            "a test host wrote report sidecars into $TUNIT_AGGREGATE_DIR:\n  " + string.Join("\n  ", sidecars));
    }

    internal static async Task AssertSameVerdicts(List<ReportMutant> expected, List<ReportMutant> actual, ProcResult r,
        string? verdictLog = null)
    {
        var expByKey = expected.ToDictionary(m => m.Key);
        var actByKey = actual.ToDictionary(m => m.Key);
        var sb = new StringBuilder();
        foreach (var m in expected.Where(m => !actByKey.ContainsKey(m.Key)))
        {
            sb.AppendLine($"  missing   : {m}");
        }

        foreach (var m in actual.Where(m => !expByKey.ContainsKey(m.Key)))
        {
            sb.AppendLine($"  unexpected: {m}");
        }

        foreach (var m in actual.Where(m => expByKey.TryGetValue(m.Key, out var e) && e.Status != m.Status))
        {
            sb.AppendLine($"  verdict   : {m.Key} expected {expByKey[m.Key].Status}, got {m.Status}");
            foreach (var row in VerdictRowsFor(verdictLog, m))
            {
                sb.AppendLine($"              {row}");
            }
        }

        await Assert.That(sb.Length == 0).IsTrue().Because(
            "mutant set / verdicts drifted from tests/fixtures/KnownVerdicts/expected-mutants.tsv:\n" + sb +
            "\nIf the change is intentional, regenerate the expectation (see class doc).\nmutate output:\n" + r.Merged);
    }

    /// <summary>The mutant's row(s) from MUTATO_VERDICT_LOG, attached to a verdict mismatch.
    /// The summary ledger cannot tell a real kill from a fabricated one; the log's `kind`
    /// column can (`res` vs `coop-timeout` / `hard-kill` / `under-ran`). CI has flaked this
    /// assertion in the inflating direction — Survived read as Killed — five times across the
    /// three tests that share this path, most recently on an engine that already carries the
    /// rerun-drift fix. Exactly one of the five named its mechanism, and only because it
    /// happened to land in the `--audit` test, whose second pass reported the kill as a
    /// cooperative timeout; the other four carried nothing that could tell a fabricated kill
    /// from a real one (#301). Cold (.cctor) mutants never reach the warm log, so an empty
    /// result is normal for those.</summary>
    static IEnumerable<string> VerdictRowsFor(string? verdictLog, ReportMutant m)
    {
        if (verdictLog is null || !File.Exists(verdictLog))
        {
            return [];
        }

        // id|status|kind|passed|failed|operator|location|symbol|envelopeCeiling — location is
        // file:line:col, so match the file:line prefix the report row carries. The trailing
        // symbol can itself contain '|' (F# pipelines) and newlines, so anchor on a row STARTING
        // with an id rather than splitting blind — a wrapped continuation is not a row.
        var prefix = $"{m.File}:{m.Line}:";
        return File.ReadLines(verdictLog)
            .Where(l => l.Length > 0 && char.IsAsciiDigit(l[0]))
            .Where(l => l.Split('|') is { Length: > 6 } f && f[6].StartsWith(prefix, StringComparison.Ordinal))
            .Select(l => "verdict-log: " + l)
            .DefaultIfEmpty("verdict-log: no warm row (cold .cctor mutant, or the log was not written)");
    }
}
