using System.Text.Json;

namespace Engine.Tests;

/// <summary>
/// A test class whose fixture takes seconds to start (Testcontainers). Each warm run builds the fixture again, with no
/// test started and so no progress, so the warm lane's inactivity window (1.5 s + grace) would hard-kill every run in
/// that set-up: every mutant Killed, a false 100%. A run's budget counts only the time a test runs, and a sweep whose
/// every warm run was hard-killed with no test running gives no score.
/// </summary>
public class SlowClassFixtureTests
{
    [Test]
    public async Task A_class_fixture_slower_than_the_inactivity_window_is_not_a_kill()
    {
        var (r, report) = Run("slow-fixture", env: []);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        await Assert.That(r.StdOut).DoesNotContain("hard-killed").Because(r.Merged);
        var rows = Harness.ParseReport(report);
        await Assert.That(rows).Contains(m => m.Line == 8 && m.Status == "Killed").Because(r.Merged);
        // Describe's mutants change an answer no test reads: with the set-up no longer read as a hang, they survive.
        var describe = rows.Where(m => m.Line == 11).ToList();
        await Assert.That(describe.Count > 0 && describe.All(m => m.Status == "Survived")).IsTrue()
            .Because(Harness.RenderRows(rows) + r.Merged);
        // Removing Settle leaves Echo's wait blocked in a run's first test, which starts before the host reports it: the
        // deadline is armed from the run's start, so the guard on that wait unwinds it (no hard kill, checked above).
        await Assert.That(rows).Contains(m => m.Line == 20 && m.Status == "Killed")
            .Because(Harness.RenderRows(rows) + r.Merged);
    }

    [Test]
    public async Task Warm_runs_stuck_in_set_up_give_no_score()
    {
        var scratch = Harness.ScratchDir("slow-fixture-hang-count");
        var (r, report) = Run("slow-fixture-hang", env: new Dictionary<string, string>
        {
            ["SLOW_FIXTURE_MS"] = "0",
            // The coverage pass builds the fixture once (--no-recheck); every warm run's never finishes. Add's runs
            // still start its quick tests, Describe's start none: every run ends stuck in the slow class's set-up.
            // Echo's test, which needs no fixture, is left out.
            ["SLOW_FIXTURE_COUNT_FILE"] = Path.Combine(scratch, "constructions"),
            ["SLOW_FIXTURE_HANG_AFTER"] = "1",
        }, "--no-recheck", "--exclude-test-class", "EchoTests");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        // No result to trust: exit 1, as an empty baseline exits, and no score printed.
        await Assert.That(r.ExitCode).IsEqualTo(1).Because(r.Merged);
        await Assert.That(r.StdOut).Contains("hard-killed with no test running").Because(r.Merged);
        await Assert.That(r.StdOut).DoesNotContain("100.0%").Because(r.Merged);
        // Nor in the JSON, where a viewer would otherwise score every stuck run as a kill.
        await Assert.That(File.Exists(report)).IsTrue().Because(r.Merged);
        using var json = JsonDocument.Parse(File.ReadAllText(report));
        await Assert.That(json.RootElement.GetProperty("config").GetProperty("noScore").GetString()!)
            .Contains("hard-killed with no test running");
        await Assert.That(Harness.ParseReport(report).Select(m => m.Status).Distinct()).IsEquivalentTo(["Ignored"])
            .Because(r.Merged);
    }

    private static (ProcResult Result, string Report) Run(string name, Dictionary<string, string> env,
        params string[] extra)
    {
        var fx = Harness.CopyFixture("SlowClassFixture", name + "-fixture");
        var report = Path.Combine(Harness.ScratchDir(name), "report.json");
        var r = Harness.MutateIn(fx, env,
            [
                "--project", Path.Combine(fx, "SlowClassFixture", "SlowClassFixture.csproj"),
                "--test-project", Path.Combine(fx, "SlowClassFixture.Tests", "SlowClassFixture.Tests.csproj"),
                "--json", report,
                "--workers", "2",
                .. extra,
            ]);
        return (r, report);
    }
}
