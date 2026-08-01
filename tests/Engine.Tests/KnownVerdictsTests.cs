using System.Text;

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

        var r = Harness.Mutate("KnownVerdicts",
            "--project", Path.Combine(fx, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--tests-project", Path.Combine(fx, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
            "--json", report,
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(File.Exists(report)).IsTrue().Because("mutato produced no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);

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
        await AssertSameVerdicts(expected, actual, r);

        // Survivors exist by design -> the exit-code contract says 2.
        await Assert.That(expected.Any(m => m.Status == "Survived")).IsTrue().Because("expectation file lost its survivors — fixture degenerate");
        await Assert.That(r.ExitCode).IsEqualTo(2);

        // Piggybacked (#51, no extra run): KnownVerdicts is a plain TUnit suite (no
        // lifecycle hooks / property injection) on the AUTO-selected host, so this run
        // must also surface the tunit-direct discoverability hint. The suppression
        // directions ride other existing runs: explicit-host on the isolated-host parity
        // run, ineligible suites in TUnitDirectHintTests.
        await Assert.That(r.StdOut).Contains("tip:");
        await Assert.That(r.StdOut).Contains("--host tunit-direct");
        await Assert.That(r.StdOut).Contains("fast direct host");
    }

    internal static async Task AssertSameVerdicts(List<ReportMutant> expected, List<ReportMutant> actual, ProcResult r)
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
        }

        await Assert.That(sb.Length == 0).IsTrue().Because(
            "mutant set / verdicts drifted from tests/fixtures/KnownVerdicts/expected-mutants.tsv:\n" + sb +
            "\nIf the change is intentional, regenerate the expectation (see class doc).\nmutate output:\n" + r.Merged);
    }
}
