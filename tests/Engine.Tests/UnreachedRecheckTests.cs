namespace Engine.Tests;

/// <summary>
/// The unreached recheck (#569), on the CachedEffect fixture. Two caches keep each text's measured width:
/// <list type="bullet">
/// <item><c>Widths</c>: every test measures a text of its own. In one lane the guard's equivalent <c>&gt;=</c> runs first
/// (Measure's first mutant, and all of them share the same covering tests), survives, and leaves every text measured, so
/// each Measure mutant after it finds its tests' answers cached and its own code never runs. The first-touch scan would
/// route these cold, so the run passes --no-recheck, standing in for a suite the scan stands down on.</item>
/// <item><c>Spans</c>: one test measures a new text on every run, so Measure runs in each mutant's warm run, and only the
/// pinned test's answer comes from the cache. The point ran, but not in the test that would kill it.</item>
/// </list>
/// </summary>
public class UnreachedRecheckTests
{
    private static ProcResult Run(string root, string report, bool recheck, string history) => Harness.MutateIn(
        root,
        new Dictionary<string, string> { ["MUTATO_UNREACHED_RECHECK"] = recheck ? "1" : "0" },
        [
            "--project", Path.Combine(root, "CachedEffect", "CachedEffect.csproj"),
            "--test-project", Path.Combine(root, "CachedEffect.Tests", "CachedEffect.Tests.csproj"),
            "--json", report,
            "--workers", "1",
            "--no-recheck",
            "--history", history,
        ]);

    /// <summary>The mutants of <paramref name="file"/>'s Measure, from the report.</summary>
    private static List<ReportMutant> Measure(string root, string report, string file)
    {
        var source = File.ReadAllLines(Path.Combine(root, "CachedEffect", file));
        var from = Array.FindIndex(source, l => l.Contains("private static int Measure", StringComparison.Ordinal)) + 1;
        var to = Array.FindIndex(source, from, l => l.StartsWith("    }", StringComparison.Ordinal)) + 1;
        return Harness.ParseReport(report)
            .Where(m => m.File.EndsWith(file, StringComparison.Ordinal) && m.Line > from && m.Line < to)
            .ToList();
    }

    /// <summary>
    /// In both caches, every Measure mutant but the equivalent one is killed, the first of them by its read in a fresh
    /// worker, and the equivalent one stays a survivor. The run names the recheck.
    ///
    /// Revert check: the first run, with the recheck off (MUTATO_UNREACHED_RECHECK=0), reads the Measure mutants after
    /// the equivalent one Survived, "all N covering test(s) passed". It also keeps the fixture honest: if it stops
    /// producing either shape, the test fails there rather than passing without testing anything. The second run reads
    /// the first's history, so a history that kept those survivors would hand them back unread.
    /// </summary>
    [Test]
    [Arguments("Widths.cs")]
    [Arguments("Spans.cs")]
    public async Task A_survivor_whose_own_code_did_not_run_is_read_again_in_a_fresh_worker(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        var root = Harness.CopyFixture("CachedEffect", "unreached-recheck-" + name);
        var scratch = Harness.ScratchDir("unreached-recheck-out-" + name);
        var history = Path.Combine(scratch, "history.bin");

        var offReport = Path.Combine(scratch, "off.json");
        var off = Run(root, offReport, recheck: false, history);
        await Assert.That(off.TimedOut).IsFalse().Because(off.Merged);
        var offMutants = Measure(root, offReport, file);
        await Assert.That(offMutants.Count(m => m.Status == "Survived")).IsGreaterThan(1).Because(
            "the fixture must leave Measure's later mutants untested in the warm lane:\n"
            + string.Join("\n", offMutants) + "\n" + off.Merged);
        await Assert.That(off.StdOut).DoesNotContain("unreached : ").Because(off.Merged);

        var report = Path.Combine(scratch, "on.json");
        // Both runs share a history, and a survivor is reused on sight: the off run's must not be.
        var r = Run(root, report, recheck: true, history);
        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert
            .That(File.Exists(report))
            .IsTrue()
            .Because("no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);

        var mutants = Measure(root, report, file);
        var all = string.Join("\n", mutants) + "\n" + r.Merged;

        var equivalent = mutants.Where(m => m.Replacement.Contains(">= 1000", StringComparison.Ordinal)).ToList();
        await Assert.That(equivalent.Count).IsEqualTo(1).Because(all);
        await Assert.That(equivalent[0].Status).IsEqualTo("Survived").Because(all);

        var rest = mutants.Except(equivalent).ToList();
        await Assert.That(rest.Count).IsGreaterThanOrEqualTo(4).Because(all);
        await Assert.That(rest.All(m => m.Status == "Killed")).IsTrue().Because(
            "a Measure mutant whose code didn't run in its killing test must not read Survived:\n" + all);
        await Assert.That(r.StdOut).Contains("unreached : ").Because(all);
    }

    /// <summary>
    /// A survivor whose point didn't run in the fresh worker either goes on to a cold full-suite run (#855), on the
    /// OrderGate fixture: its one covering test reaches Triple only after the test before it opened the gate, so run
    /// alone, in a warm worker or a fresh one, it passes without calling Triple. The whole suite kills every Triple
    /// mutant.
    ///
    /// Revert check: without the cold run the fresh read's pass stands, and the Triple mutants read Survived, "all 1
    /// covering test(s) passed" (MailMerge's StreamAsOoXmlExtensions.cs:88, whose test credit an old NUnit adapter
    /// misplaced, had the same shape).
    /// </summary>
    [Test, NotInParallel("fixture:OrderGate")]
    public async Task A_survivor_whose_code_did_not_run_in_the_fresh_worker_either_goes_to_a_cold_run()
    {
        const string fixture = "OrderGate";
        Harness.CleanFixture(fixture);
        var fx = Harness.Fixture(fixture);
        var report = Path.Combine(Harness.ScratchDir("unreached-fresh-never"), "report.json");

        var r = Harness.Mutate(fixture,
            "--project", Path.Combine(fx, fixture, fixture + ".csproj"),
            "--test-project", Path.Combine(fx, fixture + ".Tests", fixture + ".Tests.csproj"),
            "--json", report,
            "--workers", "1",
            "--no-history");

        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert
            .That(File.Exists(report))
            .IsTrue()
            .Because("no JSON report (exit " + r.ExitCode + "):\n" + r.Merged);
        var triple = Harness.ParseReport(report).Where(m => m.File.EndsWith("Gate.cs", StringComparison.Ordinal))
            .ToList();
        var all = string.Join("\n", triple) + "\n" + r.Merged;
        await Assert.That(triple).IsNotEmpty().Because(all);
        await Assert.That(triple.All(m => m.Status == "Killed")).IsTrue().Because(all);
        await Assert.That(r.StdOut).Contains("didn't run it there either").Because(all);
        await Assert.That(r.StdOut).Contains("passing, so a cold full-suite run decides them").Because(all);
    }
}
