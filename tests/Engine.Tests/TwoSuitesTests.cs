namespace Engine.Tests;

/// <summary>
/// One target, several suites (ADR 0002, #631). Lib.Tests and Lib.Integration.Tests both test Lib: every suite's
/// coverage pass runs first, then each sweeps in turn over what the ones before it didn't kill, and the run's verdict is
/// a merge of theirs. Scale survives the first suite and dies in the second; IsPositive only the second covers; Half
/// survives both, and its history entry names both, so a later run of both reuses it and a run of one alone doesn't.
/// A suite whose baseline is red stops the run before any mutant runs, though an earlier suite's was green.
///
/// Revert check: scoring both suites into one ledger lets the second suite's coverage pass mark Scale's and Half's
/// mutants NoCoverage where it didn't cover them; dropping the set of setups from reuse lets the one-suite run reuse
/// Half's survivors.
/// </summary>
[NotInParallel("fixture:TwoSuites")]
public class TwoSuitesTests
{
    private static readonly string Fx = Harness.Fixture("TwoSuites");
    private static readonly string Lib = Path.Combine(Fx, "Lib", "Lib.csproj");
    private static readonly string Unit = Path.Combine(Fx, "Lib.Tests", "Lib.Tests.csproj");
    private static readonly string Integration = Path.Combine(
        Fx,
        "Lib.Integration.Tests",
        "Lib.Integration.Tests.csproj");
    private static readonly string Red = Path.Combine(Fx, "Lib.Red.Tests", "Lib.Red.Tests.csproj");

    private static int ReusedRows(string report) => Harness.ReportMutantNodes(report)
        .Count(m => m["statusReason"]?.GetValue<string>().StartsWith("reused from the run history") == true);

    private static int Rechecked(string stdout) =>
        System.Text.RegularExpressions.Regex.Match(stdout, @"re-checked (\d+) reusable") is { Success: true } m
            ? int.Parse(m.Groups[1].Value)
            : 0;

    [Test]
    public async Task Each_suite_sweeps_what_the_ones_before_it_left_and_the_verdicts_merge()
    {
        Harness.CleanFixture("TwoSuites");
        var scratch = Harness.ScratchDir("two-suites");
        var history = Path.Combine(scratch, "history.bin");

        ProcResult Run(string report, params string[] suites) => Harness.Mutate("TwoSuites",
        [
            "--project", Lib,
            .. suites.SelectMany(s => new[] { "--tests-project", s }),
            "--json", report, "--history", history, "--workers", "2",
        ]);

        var first = Path.Combine(scratch, "first.json");
        var r = Run(first, Unit, Integration);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(File.Exists(first)).IsTrue().Because($"no JSON report (exit {r.ExitCode}):\n{r.Merged}");
        var mutants = Harness.ParseReport(first);
        var nodes = Harness.ReportMutantNodes(first);
        var rows = Harness.RenderRows(mutants);

        // Every coverage pass before any sweep, then the sweeps in the order given.
        var covering2 = r.StdOut.IndexOf("2/2 Lib.Integration.Tests — coverage pass", StringComparison.Ordinal);
        var sweeping1 = r.StdOut.IndexOf("1/2 Lib.Tests — sweep", StringComparison.Ordinal);
        var sweeping2 = r.StdOut.IndexOf("2/2 Lib.Integration.Tests — sweep", StringComparison.Ordinal);
        await Assert.That(covering2).IsGreaterThan(-1).Because(r.Merged);
        await Assert.That(sweeping1).IsGreaterThan(covering2).Because(r.Merged);
        await Assert.That(sweeping2).IsGreaterThan(sweeping1).Because(r.Merged);

        // Scale (line 8): the first suite's zero operand lets a mutant through, the second kills it, and the report
        // names the suite of the test that did.
        var scale = nodes.Where(n => n["location"]!["start"]!["line"]!.GetValue<int>() == 8).ToList();
        await Assert.That(scale.Count).IsGreaterThan(0).Because(rows);
        await Assert.That(scale.All(n => n["status"]!.GetValue<string>() == "Killed")).IsTrue().Because(rows);
        await Assert.That(scale.Any(n => n["killedBy"]?[0]?.GetValue<string>()
            .StartsWith("Lib.Integration.Tests: ") == true)).IsTrue().Because(r.Merged);

        // Half (line 11): a survivor of both suites, covered by a test of each, each named with its suite.
        var half = nodes.Where(n => n["location"]!["start"]!["line"]!.GetValue<int>() == 11
            && n["status"]!.GetValue<string>() == "Survived").ToList();
        await Assert.That(half.Count).IsGreaterThan(0).Because(rows);
        var halfCovered = half[0]["coveredBy"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();
        await Assert
            .That(halfCovered.Any(c => c.StartsWith("Lib.Tests: ")))
            .IsTrue()
            .Because(string.Join("\n", halfCovered));
        await Assert.That(halfCovered.Any(c => c.StartsWith("Lib.Integration.Tests: "))).IsTrue()
            .Because(string.Join("\n", halfCovered));

        // IsPositive (line 14): only the second suite covers it. The first's NoCoverage doesn't stand over the
        // second's survivor of the boundary mutant.
        var positive = nodes.Where(n => n["location"]!["start"]!["line"]!.GetValue<int>() == 14).ToList();
        await Assert.That(positive.Any(n => n["status"]!.GetValue<string>() == "Survived")).IsTrue().Because(rows);
        await Assert.That(positive.All(n => n["status"]!.GetValue<string>() != "NoCoverage")).IsTrue().Because(rows);
        await Assert.That(positive.SelectMany(n => n["coveredBy"]?.AsArray() ?? [])
            .All(c => c!.GetValue<string>().StartsWith("Lib.Integration.Tests: "))).IsTrue().Because(r.Merged);

        // A line per suite under the one score.
        await Assert.That(System.Text.RegularExpressions.Regex.IsMatch(r.StdOut,
            @"suite +Lib\.Tests +\d+ mutants decided · \d+ killed · \d+ survived · [\d.]+s")).IsTrue().Because(
            r.Merged);
        await Assert.That(System.Text.RegularExpressions.Regex.IsMatch(r.StdOut,
            @"suite +Lib\.Integration\.Tests +\d+ mutants decided")).IsTrue().Because(r.Merged);

        // Both suites again: every survivor is reused, under the set of setups that decided it, or re-checked.
        var survivors = mutants.Count(m => m.Status == "Survived");
        var second = Path.Combine(scratch, "second.json");
        var again = Run(second, Unit, Integration);
        await Assert.That(again.TimedOut).IsFalse().Because(again.Merged);
        await Assert.That(ReusedRows(second) + Rechecked(again.StdOut)).IsGreaterThanOrEqualTo(survivors)
            .Because(again.Merged);
        await Assert.That(string.Join(",", Harness.ParseReport(second).Select(m => m.Status)))
            .IsEqualTo(string.Join(",", mutants.Select(m => m.Status))).Because(again.Merged);

        // The first suite alone decides Half under its own setup only: the entry that both decided isn't reused.
        var alone = Path.Combine(scratch, "alone.json");
        var one = Run(alone, Unit);
        await Assert.That(one.TimedOut).IsFalse().Because(one.Merged);
        await Assert.That(ReusedRows(alone)).IsEqualTo(0).Because(one.Merged);
        // Alone, its Scale gap is a survivor again.
        await Assert.That(Harness.ParseReport(alone).Any(m => m.Line == 8 && m.Status == "Survived")).IsTrue()
            .Because(Harness.RenderRows(Harness.ParseReport(alone)));
    }

    [Test]
    public async Task A_red_baseline_in_a_later_suite_stops_the_run_before_any_mutant_runs()
    {
        Harness.CleanFixture("TwoSuites");
        var scratch = Harness.ScratchDir("two-suites-red");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("TwoSuites",
            "--project", Lib, "--tests-project", Unit, "--tests-project", Red, "--json", report, "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(1).Because(r.Merged);
        await Assert.That(r.Merged).Contains("baseline NOT green in Lib.Red.Tests");
        // The first suite's baseline ran green, and still nothing swept.
        await Assert.That(r.StdOut).Contains("baseline green").Because(r.Merged);
        await Assert.That(r.StdOut).DoesNotContain("— sweep").Because(r.Merged);
        await Assert.That(File.Exists(report)).IsFalse().Because(r.Merged);
    }

    [Test]
    public async Task A_suite_the_selection_leaves_nothing_in_is_skipped_and_said()
    {
        Harness.CleanFixture("TwoSuites");
        var scratch = Harness.ScratchDir("two-suites-selection");
        var report = Path.Combine(scratch, "report.json");

        var r = Harness.Mutate("TwoSuites",
            "--project", Lib, "--tests-project", Unit, "--tests-project", Integration, "--test-class", "UnitTests",
            "--json", report, "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
        await Assert.That(r.StdOut).Contains("Lib.Integration.Tests skipped — --test-class UnitTests matches no class")
            .Because(r.Merged);
        await Assert.That(r.StdOut).DoesNotContain("2/2 Lib.Integration.Tests — sweep").Because(r.Merged);
        // Only the selected suite decided anything: Scale's gap stands, and IsPositive is covered by nothing.
        var mutants = Harness.ParseReport(report);
        await Assert.That(mutants.Any(m => m.Line == 8 && m.Status == "Survived")).IsTrue()
            .Because(Harness.RenderRows(mutants));
        await Assert.That(mutants.Where(m => m.Line == 14).All(m => m.Status == "NoCoverage")).IsTrue()
            .Because(Harness.RenderRows(mutants));
    }

    [Test]
    public async Task Several_suites_and_several_targets_are_refused_before_building()
    {
        Harness.CleanFixture("TwoSuites");
        var other = Path.Combine(Fx, "Lib.Tests", "Lib.Tests.csproj");

        var r = Harness.Mutate("TwoSuites",
            "--project", Lib, "--project", other, "--tests-project", Unit, "--tests-project", Integration);

        await Assert.That(r.ExitCode).IsNotEqualTo(0);
        await Assert.That(r.Merged).Contains("#632");
        await Assert.That(Directory.Exists(Path.Combine(Fx, "Lib", "obj"))).IsFalse().Because(r.Merged);
    }
}
