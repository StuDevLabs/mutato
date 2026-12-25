namespace Engine.Tests;

/// <summary>
/// Clean replay, on the PoisonedCache fixture: a Scale mutant builds the cached rate table, and every later run
/// of the table's test in that worker fails. In one lane, the Scale mutants run first (two covering tests, the longest
/// budget), so without the replay the guard's equivalent mutants after them read Killed.
/// </summary>
public class CleanReplayTests
{
    private static ProcResult Run(string root, string report, bool replay, params string[] extra) => Harness.MutateIn(
        root,
        replay ? null : new Dictionary<string, string> { ["MUTATO_CLEAN_REPLAY"] = "0" },
        [
            "--project", Path.Combine(root, "PoisonedCache", "PoisonedCache.csproj"),
            "--test-project", Path.Combine(root, "PoisonedCache.Tests", "PoisonedCache.Tests.csproj"),
            "--json", report,
            "--workers", "1",
            .. extra,
        ]);

    /// <summary>The mutants on the guard in Lookup that can't fire: in a clean worker they survive.</summary>
    private static List<ReportMutant> Guard(string root, string report) => OnLine(root, report, "if (v < 0)");

    private static List<ReportMutant> OnLine(string root, string report, string code)
    {
        var lines = File.ReadAllLines(Path.Combine(root, "PoisonedCache", "Rates.cs"));
        var line = Array.FindIndex(lines, l => l.Contains(code, StringComparison.Ordinal)) + 1;
        return Harness.ParseReport(report).Where(m => m.File.EndsWith("Rates.cs", StringComparison.Ordinal)
            && m.Line == line).ToList();
    }

    /// <summary>
    /// The replay fails on the table's test with no mutant active, so the worker is replaced and the guard's mutants are
    /// re-decided where nothing ran before them: one survives. The Scale mutants, real kills, stay killed. Run 2 sees
    /// the guard's verdicts move since run 1 under the same code and tests, and says so.
    ///
    /// Revert check: the first run, with the replay off, reads every guard mutant Killed. Its kills, unchecked, must not
    /// let the second run skip their replay or reuse them.
    /// </summary>
    [Test]
    public async Task A_kill_the_worker_caused_is_re_decided_and_the_next_run_names_the_change()
    {
        var root = Harness.CopyFixture("PoisonedCache", "clean-replay");
        var scratch = Harness.ScratchDir("clean-replay-out");
        var history = Path.Combine(scratch, "history.bin");

        var offReport = Path.Combine(scratch, "off.json");
        var off = Run(root, offReport, replay: false, "--history", history);
        await Assert.That(off.TimedOut).IsFalse().Because(off.Merged);
        var guardOff = Guard(root, offReport);
        await Assert.That(guardOff.Count).IsGreaterThan(0).Because(off.Merged);
        await Assert.That(guardOff.All(m => m.Status == "Killed")).IsTrue().Because(
            "the fixture must poison the worker for the guard's mutants:\n" + string.Join("\n", guardOff) + "\n"
            + off.Merged);
        await Assert.That(off.StdOut).DoesNotContain("replay    :").Because(off.Merged);

        // Run 1's warm kills name no test, since nothing checked them: the history neither reuses them nor lets them
        // skip the replay.
        var onReport = Path.Combine(scratch, "on.json");
        var on = Run(root, onReport, replay: true, "--history", history, "--reuse");
        await Assert.That(on.TimedOut).IsFalse().Because(on.Merged);
        var guardOn = Guard(root, onReport);
        await Assert.That(guardOn.Any(m => m.Status == "Survived")).IsTrue().Because(
            string.Join("\n", guardOn) + "\n" + on.Merged);
        await Assert.That(on.StdOut).Contains("replay    :").Because(on.Merged);
        await Assert
            .That(on.StdOut)
            .DoesNotContain("not replayed: the same test killed them last run")
            .Because(on.Merged);
        await Assert.That(on.StdOut).Contains("worker(s) replaced after a mutant left its own killer failing")
            .Because(on.Merged);
        await Assert.That(on.StdOut).Contains("verdict(s) changed since last run").Because(on.Merged);
        await Assert.That(on.StdOut).Contains("Killed → Survived").Because(on.Merged);

        var scale = OnLine(root, onReport, "x * 3");
        await Assert.That(scale.Count).IsGreaterThan(0).Because(on.Merged);
        await Assert.That(scale.All(m => m.Status == "Killed")).IsTrue().Because(
            string.Join("\n", scale) + "\n" + on.Merged);
    }
}
