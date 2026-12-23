using System.Text.Json.Nodes;

namespace Engine.Tests;

/// <summary>
/// The run history end to end, on a suite whose two <c>.cctor</c> mutants run cold through a bare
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
            "--test-project", Path.Combine(fx, "TUnitColdCount.Tests/TUnitColdCount.Tests.csproj"),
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
/// Survivor reuse end to end, on a scratch copy of KnownVerdicts, whose survivors are deliberate gaps. The
/// second run takes them from the history and reaches the same verdicts as the first; a new test that covers one
/// of them is one it hasn't survived, so it runs against that test and is killed, while the rest are still reused.
///
/// Revert check: taking every steady survivor whatever covers it now leaves ZeroBlind's mutants Survived in the third
/// run, though the new test kills them.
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
            .Match(stdout, @"(\d+) survivor\(s\) and \d+ hang\(s\) reused");
        var rechecked = System.Text.RegularExpressions.Regex.Match(stdout, @"re-checked (\d+) reusable");
        return (reused.Success ? int.Parse(reused.Groups[1].Value) : 0,
            rechecked.Success ? int.Parse(rechecked.Groups[1].Value) : 0);
    }

    /// <summary>
    /// A run under a test selection records its survivors against that selection. Repeating it reuses them; a
    /// run of the whole suite decides everything again, and the test class the selection left out kills what it
    /// covers.
    /// Revert check: leaving the selection out of the history's setup lets the whole-suite run reuse the selected
    /// runs' verdicts.
    /// </summary>
    [Test]
    public async Task Survivors_under_a_test_selection_are_reused_only_under_the_same_selection()
    {
        var root = Harness.CopyFixture("KnownVerdicts", "selection-reuse");
        var scratch = Harness.ScratchDir("selection-reuse-out");
        var history = Path.Combine(scratch, "history.bin");
        // A class that closes ZeroBlind's gap, for the selection to leave out.
        File.WriteAllText(Path.Combine(root, "KnownVerdicts.Tests", "ClosingTests.cs"), """
            using KnownVerdicts;
            using TUnit.Assertions;
            using TUnit.Assertions.Extensions;
            using TUnit.Core;

            namespace KnownVerdicts.Tests;

            public class ClosingTests
            {
                [Test]
                public async Task ZeroBlind_closed() => await Assert.That(Verdicts.ZeroBlind(1, 2)).IsEqualTo(6);
            }
            """);

        ProcResult Run(string report, params string[] extra) => Harness.MutateIn(root,
        [
            "--project", Path.Combine(root, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--test-project", Path.Combine(root, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            "--history", history,
            "--reuse",
            .. extra,
        ]);

        List<string> Verdicts(string report) => Harness.ParseReport(report).Select(m => m.Status).ToList();

        static int ReusedRows(string report) => Harness.ReportMutantNodes(report)
            .Count(m => m["statusReason"]!.GetValue<string>().StartsWith("reused from the run history"));

        var first = Path.Combine(scratch, "first.json");
        var r1 = Run(first, "--exclude-test-class", "ClosingTests");
        await Assert.That(r1.TimedOut).IsFalse().Because(r1.Merged);
        var before = Verdicts(first);
        var survivors = before.Count(s => s == "Survived");
        await Assert.That(survivors).IsGreaterThan(0).Because(r1.Merged);

        // The same selection again: its survivors are reused, a rotating slice re-checked.
        var second = Path.Combine(scratch, "second.json");
        var r2 = Run(second, "--exclude-test-class", "ClosingTests");
        var (reused2, rechecked2) = Reuse(r2.StdOut);
        await Assert.That(reused2 + rechecked2).IsEqualTo(survivors).Because(r2.Merged);
        await Assert.That(reused2).IsGreaterThan(0).Because(r2.Merged);
        await Assert.That(string.Join(",", Verdicts(second))).IsEqualTo(string.Join(",", before)).Because(r2.Merged);

        // The whole suite: nothing is reused, and ClosingTests kills survivors the selected runs left.
        var whole = Path.Combine(scratch, "whole.json");
        var rw = Run(whole);
        await Assert.That(rw.TimedOut).IsFalse().Because(rw.Merged);
        await Assert.That(ReusedRows(whole)).IsEqualTo(0).Because(rw.Merged);
        var after = Verdicts(whole);
        await Assert.That(before.Where((s, i) => s == "Survived" && after[i] == "Killed").Count()).IsGreaterThan(0)
            .Because(rw.Merged);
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
            "--test-project", Path.Combine(root, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
            "--json", report,
            "--workers", "2",
            "--history", history,
            "--reuse",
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

        // Without --reuse, the same history hands back no verdict: every one is observed in the run that reports it.
        var plain = Path.Combine(scratch, "default.json");
        var rd = Harness.MutateIn(root,
        [
            "--project", Path.Combine(root, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--test-project", Path.Combine(root, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
            "--json", plain,
            "--workers", "2",
            "--history", history,
        ]);
        await Assert.That(rd.StdOut).DoesNotContain("reused, not re-run").Because(rd.Merged);
        await Assert.That(Harness.ReportMutantNodes(plain)
                .Count(m => m["statusReason"]?.GetValue<string>().StartsWith("reused from the run history") == true))
            .IsEqualTo(0).Because(rd.Merged);
        await Assert.That(string.Join(",", Verdicts(plain))).IsEqualTo(string.Join(",", before)).Because(rd.Merged);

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
        await Assert.That(r3.StdOut).Contains("survivor(s) run only their new or changed covering tests")
            .Because(r3.Merged);
        // The re-checked slice can hold any survivor: read what was reused off the report.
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

    /// <summary>
    /// Tests edited between two runs, one mutant for each way that can go: a survivor its edited test now kills, one
    /// the edited test still passes, survivors no edited test covers, and a kill whose test no longer fails.
    /// Revert checks: reusing a survivor whatever its tests' code is leaves the first Survived; running it against all
    /// its tests again loses the second's reason; reusing a kill leaves the last Killed.
    /// </summary>
    [Test]
    public async Task An_edited_test_reruns_only_what_it_can_change_and_a_kill_always_runs()
    {
        var root = Harness.CopyFixture("KnownVerdicts", "edited-tests");
        var scratch = Harness.ScratchDir("edited-tests-out");
        var history = Path.Combine(scratch, "history.bin");
        var pinned = Path.Combine(root, "KnownVerdicts.Tests", "VerdictsTests.cs");

        void WriteEdited(string tail, string tag, string more = "") => File.WriteAllText(
            Path.Combine(root, "KnownVerdicts.Tests", "EditedTests.cs"), $$"""
            using KnownVerdicts;
            using TUnit.Assertions;
            using TUnit.Assertions.Extensions;
            using TUnit.Core;

            namespace KnownVerdicts.Tests;

            public class EditedTests
            {
                [Test]
                public async Task Tail_again() => await Assert.That(Verdicts.Tail([{{tail}}])).IsEqualTo(8);

                [Test]
                public async Task Tag_again() => await Assert.That(Verdicts.Tag()).IsNotEqualTo("{{tag}}");
                {{more}}
            }
            """);

        async Task<(Dictionary<string, JsonNode> Mutants, ProcResult Run)> RunAsync(string name)
        {
            var report = Path.Combine(scratch, name);
            var r = Harness.MutateIn(root,
            [
                "--project", Path.Combine(root, "KnownVerdicts", "KnownVerdicts.csproj"),
                "--test-project", Path.Combine(root, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
                "--json", report,
                "--workers", "2",
                "--history", history,
                "--reuse",
            ]);
            await Assert.That(r.TimedOut).IsFalse().Because(r.Merged);
            // Its place in the file and its replacement: two operators can offer the same one at one place.
            return (Harness.ReportMutantNodes(report).GroupBy(
                    m => $"{m["location"]!["start"]!["line"]} {m["replacement"]}")
                .ToDictionary(g => g.Key, g => g.First()), r);
        }

        static string Status(JsonNode m) => m["status"]!.GetValue<string>();

        static string Reason(JsonNode m) => m["statusReason"]?.GetValue<string>() ?? "";

        WriteEdited("8", "x");
        var (first, r1) = await RunAsync("first.json");
        var line = File.ReadAllLines(Path.Combine(root, "KnownVerdicts", "Verdicts.cs")).ToList();

        string KeyAt(string code, string replacement) => $"{line.FindIndex(l => l.Contains(code)) + 1} {replacement}";

        var tail = KeyAt("xs.Last();", "xs.First()");
        var tag = KeyAt("=> \"tag\";", "\"\"");
        var fallback = KeyAt("Fallback()", "true");
        var atLeastTen = KeyAt("AtLeastTen(", "x > 10");
        var head = KeyAt("xs.First();", "xs.Last()");
        foreach (var key in new[] { tail, tag, fallback, atLeastTen, head })
        {
            await Assert.That(first.ContainsKey(key)).IsTrue()
                .Because($"no mutant '{key}' among: {string.Join(" | ", first.Keys)}");
        }
        foreach (var key in new[] { tail, tag, fallback, atLeastTen })
        {
            await Assert.That(Status(first[key])).IsEqualTo("Survived").Because(key + "\n" + r1.Merged);
        }
        await Assert.That(Status(first[head])).IsEqualTo("Killed").Because(r1.Merged);

        // Two elements tell Last() from First(); another string tells nothing more of the tag; one element no longer
        // tells First() from Last(); and the test added covers none of these.
        WriteEdited("7, 8", "y", """
            [Test]
                public async Task Add_again() => await Assert.That(Verdicts.Add(1, 1)).IsEqualTo(2);
            """);
        File.WriteAllText(pinned, File.ReadAllText(pinned).Replace("Verdicts.Head([1, 2])", "Verdicts.Head([1])"));
        var (second, r2) = await RunAsync("second.json");

        await Assert.That(Status(second[tail])).IsEqualTo("Killed").Because(r2.Merged);
        await Assert.That(Reason(second[tail])).DoesNotContain("reused").Because(r2.Merged);
        await Assert.That(Status(second[tag])).IsEqualTo("Survived").Because(r2.Merged);
        await Assert.That(Reason(second[tag])).Contains("it survived the other 1 in an earlier run").Because(r2.Merged);
        await Assert.That(Reason(second[fallback])).StartsWith("reused from the run history").Because(r2.Merged);
        await Assert.That(Reason(second[atLeastTen])).StartsWith("reused from the run history").Because(r2.Merged);
        await Assert.That(Status(second[head])).IsEqualTo("Survived").Because(r2.Merged);
        await Assert.That(second.Values.Where(m => Status(m) == "Killed" && Reason(m).StartsWith("reused"))).IsEmpty()
            .Because(r2.Merged);

        // The survivor that ran one of its tests was recorded with both, so nothing is left to run for it.
        var (third, r3) = await RunAsync("third.json");
        await Assert.That(Reason(third[tag])).StartsWith("reused from the run history").Because(r3.Merged);
        await Assert.That(Status(third[tail])).IsEqualTo("Killed").Because(r3.Merged);
    }
}
