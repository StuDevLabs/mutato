using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Engine.Tests;

/// <summary>
/// Several targets and several suites in one run (ADR 0002, #632). Core.Tests reaches only Core; All.Tests reaches
/// Extras directly and Core through it. Each suite builds once, instrumenting the targets it reaches, and Core compiles
/// once, in the first: the second finds it up to date and loads the same build. Each target's ids follow the one
/// before's in both suites, so a mutant answers to one id whichever suite runs it. Scale survives Core.Tests and
/// All.Tests kills it; Extras is tested by All.Tests alone.
///
/// Revert check: building every suite with every target instrumented makes Core.Tests build Extras too, and its line
/// names it; base 0 per suite instead of the run's bases makes All.Tests' Extras mutants answer to Core's ids, and
/// IsLong's mutants survive or Calc's die in the wrong suite.
/// </summary>
[NotInParallel("fixture:TargetsSuites")]
public class TargetsAndSuitesTests
{
    private static readonly string Fx = Harness.Fixture("TargetsSuites");
    private static readonly string Core = Path.Combine(Fx, "Core", "Core.csproj");
    private static readonly string Extras = Path.Combine(Fx, "Extras", "Extras.csproj");
    private static readonly string CoreTests = Path.Combine(Fx, "Core.Tests", "Core.Tests.csproj");
    private static readonly string AllTests = Path.Combine(Fx, "All.Tests", "All.Tests.csproj");

    /// <summary>Every mutant of the report, with the file it is in.</summary>
    private static List<(string File, JsonNode Mutant)> Mutants(string report) =>
        JsonNode.Parse(File.ReadAllText(report))!["files"]!.AsObject()
            .SelectMany(f => f.Value!["mutants"]!.AsArray().Select(m => (f.Key, m!)))
            .ToList();

    private static int Line(JsonNode m) => m["location"]!["start"]!["line"]!.GetValue<int>();

    private static string Status(JsonNode m) => m["status"]!.GetValue<string>();

    private static IEnumerable<string> Tests(JsonNode m, string key) =>
        (m[key]?.AsArray() ?? []).Select(t => t!.GetValue<string>());

    private static Guid Mvid(string dll)
    {
        using var pe = new PEReader(File.OpenRead(dll));
        var md = pe.GetMetadataReader();
        return md.GetGuid(md.GetModuleDefinition().Mvid);
    }

    private static string LineOf(string stdout, string start) =>
        stdout.Split('\n').FirstOrDefault(l => l.Contains(start, StringComparison.Ordinal)) ?? "";

    [Test]
    public async Task Each_suite_tests_the_targets_it_reaches_under_one_set_of_ids()
    {
        Harness.CleanFixture("TargetsSuites");
        var scratch = Harness.ScratchDir("targets-suites");
        var history = Path.Combine(scratch, "history");

        ProcResult Run(string report) => Harness.Mutate("TargetsSuites",
            "--project", Extras, "--project", Core,
            "--tests-project", CoreTests, "--tests-project", AllTests,
            "--json", report, "--history", history, "--workers", "2");

        var first = Path.Combine(scratch, "first.json");
        var r = Run(first);

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(File.Exists(first)).IsTrue().Because($"no JSON report (exit {r.ExitCode}):\n{r.Merged}");
        var mutants = Mutants(first);
        var rows = Harness.RenderRows(Harness.ParseReport(first));

        // Each suite's build instruments the targets it reaches, and only those.
        var coreBuild = LineOf(r.StdOut, "single-pass: building Core.Tests.csproj");
        var allBuild = LineOf(r.StdOut, "single-pass: building All.Tests.csproj");
        await Assert.That(coreBuild).Contains("instrumented Core.dll").Because(r.Merged);
        await Assert.That(coreBuild).DoesNotContain("Extras.dll").Because(r.Merged);
        await Assert.That(allBuild).Contains("Core.dll").And.Contains("Extras.dll").Because(r.Merged);

        // Core compiles once: the second suite's build finds it up to date, and both suites load the same build.
        await Assert.That(r.StdOut).Contains("(Core.dll up to date)").Because(r.Merged);
        await Assert.That(Mvid(Harness.Instrumented(Fx, "All.Tests", "Core.dll")))
            .IsEqualTo(Mvid(Harness.Instrumented(Fx, "Core.Tests", "Core.dll")));

        // One set of ids over both targets, unbroken from 1: Core's, then Extras'.
        var ids = mutants.Select(m => int.Parse(m.Mutant["id"]!.GetValue<string>())).ToList();
        await Assert.That(ids.Distinct().Count()).IsEqualTo(ids.Count);
        await Assert.That(ids.Order().ToList()).IsEquivalentTo(Enumerable.Range(1, ids.Count).ToList());
        var calc = mutants.Where(m => m.File.EndsWith("Calc.cs")).Select(m => m.Mutant).ToList();
        var words = mutants.Where(m => m.File.EndsWith("Words.cs")).Select(m => m.Mutant).ToList();
        await Assert.That(calc.Count).IsGreaterThan(0).Because(rows);
        await Assert.That(words.Count).IsGreaterThan(0).Because(rows);

        // Add (line 7): the first suite pins it.
        var add = calc.Where(m => Line(m) == 7).ToList();
        await Assert.That(add.Count).IsGreaterThan(0).Because(rows);
        await Assert.That(add.All(m => Status(m) == "Killed")).IsTrue().Because(rows);
        await Assert.That(add.All(m => Tests(m, "killedBy").All(t => t.StartsWith("Core.Tests: ")))).IsTrue()
            .Because(r.Merged);

        // Scale (line 10): the first suite's zero operand lets its mutants through, and the second kills them.
        var scale = calc.Where(m => Line(m) == 10).ToList();
        await Assert.That(scale.Count).IsGreaterThan(0).Because(rows);
        await Assert.That(scale.All(m => Status(m) == "Killed")).IsTrue().Because(rows);
        await Assert.That(scale.Any(m => Tests(m, "killedBy").Any(t => t.StartsWith("All.Tests: ")))).IsTrue()
            .Because(r.Merged);

        // IsLong (Words line 7): only the second suite reaches Extras, so only its tests cover it, and they pin it.
        await Assert.That(words.All(m => Status(m) == "Killed")).IsTrue().Because(rows);
        await Assert.That(words.SelectMany(m => Tests(m, "coveredBy").Concat(Tests(m, "killedBy")))
            .All(t => t.StartsWith("All.Tests: "))).IsTrue().Because(r.Merged);

        // A line per target and per suite under the one score, and a history file per target.
        await Assert.That(r.Merged).Contains("target    Core.dll").And.Contains("target    Extras.dll");
        await Assert.That(Regex.IsMatch(r.StdOut, @"suite +Core\.Tests +\d+ mutants decided")).IsTrue()
            .Because(r.Merged);
        await Assert.That(Regex.IsMatch(r.StdOut, @"suite +All\.Tests +\d+ mutants decided")).IsTrue()
            .Because(r.Merged);
        await Assert.That(File.Exists(history + ".Core.bin")).IsTrue().Because(r.Merged);
        await Assert.That(File.Exists(history + ".Extras.bin")).IsTrue().Because(r.Merged);

        // Again: both targets' files read back, and every verdict comes out the same.
        var second = Path.Combine(scratch, "second.json");
        var again = Run(second);
        await Assert.That(again.TimedOut).IsFalse().Because(again.Merged);
        await Assert.That(File.Exists(second)).IsTrue().Because(again.Merged);
        await Assert.That(string.Join(",", Harness.ParseReport(second).Select(m => m.Status)))
            .IsEqualTo(string.Join(",", Harness.ParseReport(first).Select(m => m.Status))).Because(again.Merged);
    }

    [Test]
    public async Task A_target_no_suite_reaches_and_a_suite_that_reaches_none_are_refused_before_building()
    {
        Harness.CleanFixture("TargetsSuites");
        var scratch = Harness.ScratchDir("targets-suites-unreached");
        var stray = Path.Combine(scratch, "Stray", "Stray.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(stray)!);
        File.WriteAllText(stray, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var idle = Path.Combine(scratch, "Idle.Tests", "Idle.Tests.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(idle)!);
        File.WriteAllText(idle, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var unreached = Harness.Mutate("TargetsSuites",
            "--project", Core, "--project", stray, "--tests-project", CoreTests, "--tests-project", AllTests);

        await Assert.That(unreached.ExitCode).IsNotEqualTo(0);
        await Assert.That(unreached.Merged).Contains(
            "none of Core.Tests.csproj, All.Tests.csproj references Stray.csproj");

        var idleSuite = Harness.Mutate("TargetsSuites",
            "--project", Core, "--project", Extras, "--tests-project", AllTests, "--tests-project", idle);

        await Assert.That(idleSuite.ExitCode).IsNotEqualTo(0);
        await Assert.That(idleSuite.Merged).Contains(
            "Idle.Tests.csproj doesn't reference any of Core.csproj, Extras.csproj");
        await Assert.That(Directory.Exists(Path.Combine(Fx, "Core", "obj"))).IsFalse().Because(idleSuite.Merged);
    }
}
