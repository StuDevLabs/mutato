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
