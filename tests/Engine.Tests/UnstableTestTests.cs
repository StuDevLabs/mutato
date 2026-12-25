namespace Engine.Tests;

/// <summary>
/// A test that calls a live service, which stops answering once the run has called it (the UnstableTest fixture). It
/// then fails whatever the mutant does, with no mutant active too. Each mutant it "killed" is decided on its other
/// tests, and one that only it covers is left unconfirmed, not scored as Killed.
///
/// Revert check: without the pass, every covered mutant reads Killed.
/// </summary>
public class UnstableTestTests
{
    [Test]
    public async Task A_kill_by_a_test_that_fails_with_no_mutant_too_is_not_taken()
    {
        var root = Harness.CopyFixture("UnstableTest", "unstable-test");
        var report = Path.Combine(Harness.ScratchDir("unstable-test-out"), "report.json");
        var r = Harness.MutateIn(root,
            "--project", Path.Combine(root, "UnstableTest", "UnstableTest.csproj"),
            "--test-project", Path.Combine(root, "UnstableTest.Tests", "UnstableTest.Tests.csproj"),
            "--json", report,
            "--workers", "1",
            // The service answers the coverage pass alone.
            "--no-recheck");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        var rows = Harness.ParseReport(report);
        var dump = string.Join("\n", rows) + "\n" + r.Merged;
        var lines = File.ReadAllLines(Path.Combine(root, "UnstableTest", "Prices.cs"));

        List<ReportMutant> On(string code)
        {
            var line = Array.FindIndex(lines, l => l.Contains(code, StringComparison.Ordinal)) + 1;
            return rows.Where(m => m.Line == line).ToList();
        }

        await Assert.That(On("x * 3")).IsNotEmpty().Because(dump);
        await Assert.That(On("x * 3").All(m => m.Status == "Killed")).IsTrue().Because(dump);
        foreach (var code in new[] { "x + 7", "x - 5" })
        {
            await Assert.That(On(code)).IsNotEmpty().Because(dump);
            await Assert.That(On(code).All(m => m.Status == "Ignored")).IsTrue().Because(dump);
        }

        // Its test passed its own clean replay, by luck, and quotes the failure the other test of its class gave.
        await Assert.That(On("x - 9")).IsNotEmpty().Because(dump);
        await Assert.That(On("x - 9").All(m => m.Status == "Survived")).IsTrue().Because(dump);

        await Assert.That(r.StdOut).Contains("can fail with no mutant active").Because(r.Merged);
        await Assert.That(r.StdOut).Contains("--exclude-test-class UnstableTest.Tests.LiveTests").Because(r.Merged);
        await Assert.That(r.StdOut).DoesNotContain("left unconfirmed by the alone pass").Because(r.Merged);
    }
}
