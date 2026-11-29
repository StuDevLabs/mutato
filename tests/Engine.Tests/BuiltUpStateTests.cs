namespace Engine.Tests;

/// <summary>
/// A clean replay's fresh read that can't speak for the whole suite (#683), on the BuiltUpState fixture: Unmark's mutant
/// runs first in the lane and leaves marks behind, so the Recycle mutant's warm kill fails its clean replay too and is
/// re-decided in a fresh worker. There its one covering test passes, but the item it leaves in the pool fails a later
/// test that doesn't cover it, as Handlebars' never-cleared pooled dictionary fails tests that never reach the clear.
/// The fresh read can't tell that from a leftover, so a cold full-suite run decides, and kills it.
///
/// Revert check: before #683 the Recycle mutant read Survived, "fresh worker, re-decided after its failing test failed
/// again with no mutant active: all 1 covering test(s) passed".
/// </summary>
public class BuiltUpStateTests
{
    [Test, NotInParallel("fixture:BuiltUpState")]
    public async Task A_fresh_pass_after_a_failed_clean_replay_goes_to_a_cold_full_suite_run()
    {
        var root = Harness.CopyFixture("BuiltUpState", "built-up-state");
        var report = Path.Combine(Harness.ScratchDir("built-up-state-out"), "report.json");
        var r = Harness.MutateIn(
            root,
            "--project", Path.Combine(root, "BuiltUpState", "BuiltUpState.csproj"),
            "--tests-project", Path.Combine(root, "BuiltUpState.Tests", "BuiltUpState.Tests.csproj"),
            "--json", report,
            "--workers", "1");

        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);

        var nodes = Harness.ReportMutantNodes(report);
        var dump = string.Join("\n", nodes.Select(n => n.ToJsonString())) + "\n" + r.Merged;
        var lines = File.ReadAllLines(Path.Combine(root, "BuiltUpState", "Pool.cs"));

        (string Status, string Reason) On(string code)
        {
            var line = Array.FindIndex(lines, l => l.Contains(code, StringComparison.Ordinal)) + 1;
            var node = nodes.Single(n => n["location"]!["start"]!["line"]!.GetValue<int>() == line);
            return (node["status"]!.GetValue<string>(), node["statusReason"]?.GetValue<string>() ?? "");
        }

        // Unmark's mutant ran first and left its marks: the Recycle mutant's warm kill failed its clean replay.
        await Assert.That(r.StdOut).Contains("1 failed there too").Because(r.Merged);

        var recycle = On("s_items.Clear();");
        await Assert.That(recycle.Status).IsEqualTo("Killed").Because(dump);
        await Assert.That(recycle.Reason).StartsWith("cold one-shot (a fresh worker's reading left it in doubt)")
            .Because(dump);
        await Assert.That(recycle.Reason).Contains("The_pool_is_empty_after_recycling").Because(dump);
        await Assert.That(r.StdOut).Contains("so a cold full-suite run decides them").Because(r.Merged);
    }
}
