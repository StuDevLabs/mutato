using System.Text.Json.Nodes;

namespace Engine.Tests;

/// <summary>
/// The run history end to end (#501), on a suite whose two <c>.cctor</c> mutants run cold through a bare
/// <c>dotnet exec</c> of TUnit's runner. The first run names the cold kill's test from what the runner prints
/// and writes it down; the second decides that kill on the test alone, in a fresh worker, and reaches the same
/// verdicts.
///
/// Revert check: without the known-killer step the second run's note is missing, and without the printed-name
/// resolution the report names no killer for the cold kill and the history has none to try.
/// </summary>
public class RunHistoryTests
{
    [Test, NotInParallel("fixture:TUnitColdCount")]
    public async Task A_cold_kill_is_decided_on_last_runs_killer_alone()
    {
        Harness.CleanFixture("TUnitColdCount");
        var fx = Harness.Fixture("TUnitColdCount");
        var scratch = Harness.ScratchDir("run-history");
        var history = Path.Combine(scratch, "history.bin");

        string[] Args(string report) =>
        [
            "--project", Path.Combine(fx, "TUnitColdCount/TUnitColdCount.csproj"),
            "--tests-project", Path.Combine(fx, "TUnitColdCount.Tests/TUnitColdCount.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            "--history", history,
        ];

        var first = Path.Combine(scratch, "first.json");
        // The fixture's whole suite runs in a second, under what trying a test alone is worth on a real suite.
        var env = new Dictionary<string, string> { ["MUTATO_KNOWN_KILLER_PAYOFF"] = "0" };
        var r1 = Harness.Mutate("TUnitColdCount", env, Args(first));
        await Assert.That(r1.TimedOut).IsFalse().Because("mutato timed out:\n" + r1.Merged);
        var killed = Harness.ReportMutantNodes(first).Single(m => m["replacement"]!.GetValue<string>() == "10 - 5");
        await Assert.That(killed["status"]!.GetValue<string>()).IsEqualTo("Killed").Because(r1.Merged);
        await Assert.That(killed["killedBy"]?[0]?.GetValue<string>()).Contains("Max_is_pinned").Because(r1.Merged);

        await Assert.That(File.Exists(history)).IsTrue().Because(r1.Merged);
        await Assert.That(r1.StdOut).Contains("history   2 mutant(s)").Because(r1.Merged);

        var second = Path.Combine(scratch, "second.json");
        var r2 = Harness.Mutate("TUnitColdCount", env, Args(second));
        await Assert.That(r2.TimedOut).IsFalse().Because("mutato timed out:\n" + r2.Merged);
        await Assert.That(r2.StdOut).Contains("1 cold mutant(s) killed by last run's killer alone").Because(r2.Merged);
        var statuses = Harness.ParseReport(second).ToDictionary(m => m.Replacement, m => m.Status);
        await Assert.That(statuses["10 - 5"]).IsEqualTo("Killed").Because(r2.Merged);
        await Assert.That(statuses["2 - 3"]).IsEqualTo("Survived").Because(r2.Merged);
    }
}

/// <summary>
/// Survivor reuse end to end (#502), on a scratch copy of KnownVerdicts, whose survivors are deliberate gaps. The
/// second run takes them from the history and reaches the same verdicts as the first; a new test that covers one
/// of them changes its covering tests, so it is re-run and killed while the rest are still reused.
///
/// Revert check: dropping the covering-tests comparison from the reuse rule leaves ZeroBlind's mutants Survived in
/// the third run, though the new test kills them.
/// </summary>
[NotInParallel("fixture:KnownVerdicts")]
public class SurvivorReuseTests
{
    /// <summary>Survivors reused and verdicts re-checked, from the run's two history notes.</summary>
    private static (int Reused, int Rechecked) Reuse(string stdout)
    {
        var reused = System
            .Text
            .RegularExpressions
            .Regex
            .Match(stdout, @"(\d+) survivor\(s\), \d+ kill\(s\) and \d+ hang\(s\) reused");
        var rechecked = System.Text.RegularExpressions.Regex.Match(stdout, @"re-checked (\d+) reusable");
        return (reused.Success ? int.Parse(reused.Groups[1].Value) : 0,
            rechecked.Success ? int.Parse(rechecked.Groups[1].Value) : 0);
    }

    [Test]
    public async Task Survivors_are_reused_until_a_new_test_covers_them()
    {
        var root = Harness.CopyFixture("KnownVerdicts", "survivor-reuse");
        var scratch = Harness.ScratchDir("survivor-reuse-out");
        var history = Path.Combine(scratch, "history.bin");

        ProcResult Run(string report, params string[] extra) => Harness.MutateIn(root,
        [
            "--project", Path.Combine(root, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--tests-project", Path.Combine(root, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            "--history", history,
            .. extra,
        ]);
        // ParseReport's order is stable for one source, and two mutants can share line, operator and replacement.
        List<string> Verdicts(string report) => Harness.ParseReport(report).Select(m => m.Status).ToList();

        var first = Path.Combine(scratch, "first.json");
        var r1 = Run(first);
        await Assert.That(r1.TimedOut).IsFalse().Because(r1.Merged);
        var before = Verdicts(first);
        var survivors = before.Count(s => s == "Survived");
        await Assert.That(survivors).IsGreaterThan(0).Because(r1.Merged);

        var second = Path.Combine(scratch, "second.json");
        var r2 = Run(second);
        // Every survivor is reusable; a rotating slice of them is re-run as the run's re-check instead.
        var (reused2, rechecked2) = Reuse(r2.StdOut);
        await Assert.That(reused2 + rechecked2).IsEqualTo(survivors).Because(r2.Merged);
        await Assert.That(reused2).IsGreaterThan(0).Because(r2.Merged);
        await Assert.That(string.Join(",", Verdicts(second))).IsEqualTo(string.Join(",", before)).Because(r2.Merged);
        await Assert.That(Harness.ReportMutantNodes(second)
                .Where(m => m["status"]!.GetValue<string>() == "Survived")
                .Count(m => m["statusReason"]!.GetValue<string>().StartsWith("reused from the run history")))
            .IsEqualTo(reused2).Because(r2.Merged);

        var fresh = Path.Combine(scratch, "fresh.json");
        var rf = Run(fresh, "--no-reuse");
        await Assert.That(rf.StdOut).DoesNotContain("reused, not re-run").Because(rf.Merged);
        await Assert.That(rf.StdOut).DoesNotContain("re-checked").Because(rf.Merged);
        await Assert.That(string.Join(",", Verdicts(fresh))).IsEqualTo(string.Join(",", before)).Because(rf.Merged);

        // Close ZeroBlind's gap: non-zero operands tell every variant apart.
        var testsFile = Path.Combine(root, "KnownVerdicts.Tests", "VerdictsTests.cs");
        var src = File.ReadAllText(testsFile);
        var at = src.LastIndexOf('}');
        File.WriteAllText(testsFile, src[..at] + """

                [Test]
                public async Task ZeroBlind_closed() => await Assert.That(Verdicts.ZeroBlind(1, 2)).IsEqualTo(6);
            }

            """);

        var third = Path.Combine(scratch, "third.json");
        var r3 = Run(third);
        await Assert.That(r3.TimedOut).IsFalse().Because(r3.Merged);
        var after = Verdicts(third);
        await Assert.That(after.Count).IsEqualTo(before.Count).Because(r3.Merged);
        var closed = before.Select((s, i) => (s, i)).Where(x => x.s == "Survived" && after[x.i] == "Killed").ToList();
        await Assert.That(closed).IsNotEmpty().Because(r3.Merged);
        // The new test changes the suite, so the cold .cctor survivor, which any test can reach, is re-run too; the
        // warm survivors the new test doesn't cover are still reused.
        var cold = Harness.ReportMutantNodes(third).Where(m => m["status"]!.GetValue<string>() == "Survived"
            && m["statusReason"]!.GetValue<string>().StartsWith("cold one-shot")).ToList();
        await Assert.That(cold.Count).IsEqualTo(1).Because(r3.Merged);
        // By now kills are reusable too, so the re-checked slice mixes both: read what was reused off the report.
        var (reused3, _) = Reuse(r3.StdOut);
        var rows = Harness.ReportMutantNodes(third);

        bool IsReused(JsonNode m) => m["statusReason"]!.GetValue<string>().StartsWith("reused from the run history");

        await Assert.That(rows.Count(m => m["status"]!.GetValue<string>() == "Survived" && IsReused(m))).IsEqualTo(
                reused3)
            .Because(r3.Merged);
        await Assert.That(reused3).IsLessThanOrEqualTo(survivors - closed.Count - cold.Count).Because(r3.Merged);
        // The survivors the new test closed were run and observed, never taken from the history.
        var parsed = Harness.ParseReport(third);
        var closedKeys = closed.Select(
            x => (parsed[x.i].Line, parsed[x.i].Mutato, parsed[x.i].Replacement)).ToHashSet();
        await Assert.That(rows.Where(m => closedKeys.Contains((m["location"]!["start"]!["line"]!.GetValue<int>(),
                m["mutatorName"]!.GetValue<string>(), m["replacement"]!.GetValue<string>())))
                .Any(IsReused)).IsFalse().Because(r3.Merged);
    }
}
