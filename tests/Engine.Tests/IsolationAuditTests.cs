using System.Text.RegularExpressions;

namespace Engine.Tests;

/// <summary>
/// The isolation audit (#170) re-runs mutants that have already been scored, so its one
/// non-negotiable property is that it changes nothing it observes: same mutant set, same
/// verdicts, same exit code as the identical run without it. A regression here would be
/// especially nasty — the audit exists to make results trustworthy, so an audit that
/// perturbs results defeats its own purpose while looking like it's working.
///
/// The positive case (an audit that FINDS contamination) is not fixture-testable without
/// flakiness: contamination is by definition a race for which mutant reaches a cached
/// static first, so a fixture that reliably diverges would have to be so degenerate it
/// stopped resembling the real failure. It is covered instead by the CSLA reproduction in
/// docs/REALWORLD-CSLA-ISOLATION.md, which is deterministic in aggregate (6-10 of 200) but
/// not per-mutant.
/// </summary>
[NotInParallel("fixture-copy:IsolationAudit")]
public class IsolationAuditTests
{
    [Test]
    public async Task Audit_of_a_clean_fixture_reports_clean_and_changes_no_verdict()
    {
        // Scratch copy of KnownVerdicts (expected-mutants.tsv rides along): --audit 100
        // doubles the warm phase, so keeping it off the shared fixture's lane buys the
        // most parallel wall time of any split.
        var fx = Harness.CopyFixture("KnownVerdicts", "isolation-audit-fixture");
        var scratch = Harness.ScratchDir("isolation-audit");
        var report = Path.Combine(scratch, "report.json");
        var verdictLog = Path.Combine(scratch, "verdicts.log");

        // 100%: every warm mutant is re-decided, so the "changes nothing" claim is checked
        // against the whole catalog rather than a sample that might miss the one that drifts.
        var r = Harness.MutateIn(fx,
            new Dictionary<string, string> { ["MUTATO_VERDICT_LOG"] = verdictLog },
            "--project", Path.Combine(fx, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--tests-project", Path.Combine(fx, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            "--audit", "100");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert
            .That(File.Exists(report))
            .IsTrue()
            .Because("mutato produced no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);

        await Assert.That(r.StdOut).Contains("audit clean").Because(
            "the KnownVerdicts fixture holds no cross-mutant state, so the audit must not flag it:\n"
            + r.Merged + FlaggedVerdictRows(r.StdOut, verdictLog));

        // The audit's own phase row must show up in the ledger, otherwise "clean" could just
        // mean the pass silently never ran.
        var phase = Regex.Match(r.StdOut, @"^\s*audit\s+([\d.]+)s", RegexOptions.Multiline);
        await Assert.That(phase.Success).IsTrue().Because("no audit phase row in the summary ledger:\n" + r.Merged);

        // Same expectation file the un-audited run is held to (KnownVerdictsTests) — the audit
        // restores the first pass's verdicts, so the report must be byte-identical in content.
        var expected = Harness.ParseRows(File.ReadAllText(Path.Combine(fx, "expected-mutants.tsv")));
        await KnownVerdictsTests.AssertSameVerdicts(expected, Harness.ParseReport(report), r, verdictLog);
        await Assert.That(r.ExitCode).IsEqualTo(0); // survivors exist by design; no break threshold
    }

    /// <summary>
    /// The <c>MUTATO_VERDICT_LOG</c> rows for every mutant the audit note names, appended to that
    /// assertion's failure.
    /// <para>The summary note says WHICH mutant flipped but not what the two passes saw, and those
    /// are different failures with different owners. A flip whose audit row reads
    /// <c>audit:coop-timeout</c> / <c>audit:hard-kill</c> / <c>audit:under-ran</c> is a budget
    /// story — inferred, not observed — and would not even have reached the evidence list had the
    /// inference been recorded; one that reads <c>audit:res</c> with <c>failed &gt; 0</c> means a
    /// covering test genuinely reported a failure with a mutant this fixture pins as a survivor,
    /// which is the open half of #301 and a much sharper thing to hand to #320. The rows carry the
    /// passed/failed counts, so they separate the two; the note alone cannot. Both passes append
    /// here — the audit's rows are tagged <c>audit:</c> — so a failure shows the pair side by
    /// side.</para>
    /// </summary>
    private static string FlaggedVerdictRows(string stdout, string verdictLog)
    {
        if (!File.Exists(verdictLog))
        {
            return "";
        }

        // Note rows are `#<id> <location> <First> → <Second>   (<operator|reason>)`, emitted by
        // both the divergence list and the timing note. Take the ids from there rather than
        // re-deriving the sample: whichever list the engine chose to print is the one to explain.
        var ids = Regex.Matches(stdout, @"^\s+#(\d+)\s+\S+\s+\w+ → \w+", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0)
        {
            return "";
        }

        // id|status|kind|passed|failed|operator|location|symbol|envelopeCeiling. The trailing
        // symbol can contain '|' and newlines, so only rows STARTING with an id are rows.
        var rows = File.ReadLines(verdictLog)
            .Where(l => l.Length > 0 && char.IsAsciiDigit(l[0]))
            .Where(l => l.Split('|') is { Length: > 6 } f && ids.Contains(f[0]))
            .ToList();
        return "\nMUTATO_VERDICT_LOG rows for the flagged mutants "
            + "(id|status|kind|passed|failed|operator|location|symbol|envelope):\n"
            + (rows.Count > 0 ? string.Join("\n", rows.Select(l => "  " + l)) : "  none — the log was not written");
    }

    [Test]
    public async Task Audit_needs_two_lanes_and_says_so_at_workers_1()
    {
        var fx = Harness.CopyFixture("KnownVerdicts", "isolation-audit-w1-fixture");
        var report = Path.Combine(Harness.ScratchDir("isolation-audit-w1"), "report.json");

        // One worker is one process: the second pass would inherit the first pass's frozen
        // state and agree with it for the wrong reason, so the audit declines rather than
        // reporting a clean bill of health it cannot back up.
        var r = Harness.MutateIn(fx,
            "--project", Path.Combine(fx, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--tests-project", Path.Combine(fx, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
            "--json", report,
            "--workers", "1",
            "--audit", "100");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("isolation audit skipped").Because(
            "at --workers 1 the audit must decline explicitly, not silently pass:\n" + r.Merged);
        await Assert.That(r.StdOut).DoesNotContain("audit clean").Because(
            "a skipped audit must never read as a clean one:\n" + r.Merged);
    }
}
