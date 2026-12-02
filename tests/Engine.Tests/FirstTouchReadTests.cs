namespace Engine.Tests;

/// <summary>
/// The first-touch read (#701), on CachedEffect's <c>Widths</c>: a memo keeps each text's measured width for the life of
/// the process. In one lane the guard's equivalent <c>&gt;=</c> runs first (Measure's first mutant, and all of them share
/// the same covering tests), survives, and leaves every text measured, so each Measure mutant after it finds its tests'
/// answers cached. The second unmutated pass finds Measure's mutants first-touch only and reroutes them cold, unless its
/// budget is spent: MUTATO_FIRST_TOUCH_BUDGET_MS=0 spends it, leaving every one in the warm lane, as a slow suite would.
/// </summary>
public class FirstTouchReadTests
{
    private static ProcResult Run(string root, string report, Dictionary<string, string> env, string? history = null) =>
        Harness.MutateIn(
            root,
            env,
            [
                "--project", Path.Combine(root, "CachedEffect", "CachedEffect.csproj"),
                "--test-project", Path.Combine(root, "CachedEffect.Tests", "CachedEffect.Tests.csproj"),
                "--json", report,
                "--workers", "1",
                "--recheck",
                .. history is null ? (string[])[] : ["--history", history],
            ]);

    /// <summary>Widths' Measure mutants, from the report, in a stable order. An unverified survivor is Ignored in the
    /// JSON (#769); it reads Survived here, the verdict the warm lane gave it, as there are no data mutants in Measure.</summary>
    private static List<ReportMutant> Measure(string root, string report)
    {
        var source = File.ReadAllLines(Path.Combine(root, "CachedEffect", "Widths.cs"));
        var from = Array.FindIndex(source, l => l.Contains("private static int Measure", StringComparison.Ordinal)) + 1;
        var to = Array.FindIndex(source, from, l => l.StartsWith("    }", StringComparison.Ordinal)) + 1;
        return Harness.ParseReport(report)
            .Where(m => m.File.EndsWith("Widths.cs", StringComparison.Ordinal) && m.Line > from && m.Line < to)
            .Select(m => m.Status == "Ignored" ? m with { Status = "Survived" } : m)
            .OrderBy(m => m.Key, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// With every first-touch mutant left warm, the read gives Measure's mutants the verdicts a cold full-suite run gives
    /// them, and the run names it. A second run on the first's history keeps them: a kill read once isn't reused yet, so
    /// the warm survivor is read again as a survivor of last run's kill, with the same file tests.
    ///
    /// Revert check: with the read off (MUTATO_FIRST_TOUCH_READ=0), the Measure mutants after the equivalent one read
    /// Survived where the cold run kills them. That arm also keeps the fixture honest: if the lane stops hiding them, the
    /// test fails there rather than passing without testing anything.
    /// </summary>
    [Test]
    public async Task A_first_touch_survivor_left_warm_is_read_again_in_a_fresh_worker()
    {
        var root = Harness.CopyFixture("CachedEffect", "first-touch-read");
        var scratch = Harness.ScratchDir("first-touch-read-out");

        var coldReport = Path.Combine(scratch, "cold.json");
        var cold = Run(root, coldReport, new());
        await Assert.That(cold.TimedOut).IsFalse().Because(cold.Merged);
        await Assert.That(cold.StdOut).DoesNotContain("left in warm lanes").Because(cold.Merged);
        var reference = Measure(root, coldReport);
        await Assert.That(reference.Count(m => m.Status == "Killed")).IsGreaterThanOrEqualTo(4).Because(
            string.Join("\n", reference) + "\n" + cold.Merged);

        var offReport = Path.Combine(scratch, "off.json");
        var off = Run(root, offReport,
            new() { ["MUTATO_FIRST_TOUCH_BUDGET_MS"] = "0", ["MUTATO_FIRST_TOUCH_READ"] = "0" });
        await Assert.That(off.TimedOut).IsFalse().Because(off.Merged);
        var offMutants = Measure(root, offReport);
        var hidden = offMutants.Zip(reference).Count(p => p.First.Status == "Survived" && p.Second.Status == "Killed");
        await Assert.That(hidden).IsGreaterThanOrEqualTo(2).Because(
            "the warm lane must hide Measure's later mutants behind the memo:\n" + string.Join("\n", offMutants) + "\n"
            + off.Merged);
        await Assert.That(off.StdOut).DoesNotContain("left warm read again").Because(off.Merged);
        // Left warm and unread, they are unverified: Ignored in the JSON, so a Stryker-schema reader leaves them out of
        // its score as the console does (#769), with the verdict they had leading the statusReason.
        var unverified = Harness.ReportMutantNodes(offReport)
            .Where(m => m["statusReason"]?.GetValue<string>().StartsWith(
                "unverified: Survived",
                StringComparison.Ordinal)
                == true)
            .ToList();
        await Assert.That(unverified.Count).IsGreaterThanOrEqualTo(hidden).Because(off.Merged);
        await Assert.That(unverified.All(m => m["status"]!.GetValue<string>() == "Ignored")).IsTrue();

        var history = Path.Combine(scratch, "history.bin");
        var onReport = Path.Combine(scratch, "on.json");
        var on = Run(root, onReport, new() { ["MUTATO_FIRST_TOUCH_BUDGET_MS"] = "0" }, history);
        await Assert.That(on.TimedOut).IsFalse().Because(on.Merged);
        await Assert
            .That(File.Exists(onReport))
            .IsTrue()
            .Because("no JSON report (exit " + on.ExitCode + "):\n" + on.Merged);
        await Assert.That(string.Join("\n", Measure(root, onReport))).IsEqualTo(string.Join("\n", reference))
            .Because(on.Merged);
        await Assert.That(on.StdOut).Contains("left warm read again in a fresh worker").Because(on.Merged);

        var againReport = Path.Combine(scratch, "again.json");
        var again = Run(root, againReport, new() { ["MUTATO_FIRST_TOUCH_BUDGET_MS"] = "0" }, history);
        await Assert.That(again.TimedOut).IsFalse().Because(again.Merged);
        await Assert.That(string.Join("\n", Measure(root, againReport))).IsEqualTo(string.Join("\n", reference))
            .Because(again.Merged);
    }
}
